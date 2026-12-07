using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Huishoudboek.Core;
using Huishoudboek.Infrastructure;
using Huishoudboek.Service;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;

internal static class CryptoSyncTests
{
    internal const string RemoveSchema26Tables = CategoryHierarchyTests.RemoveSchema29Column + "DROP TABLE crypto_sync_state; DROP TABLE crypto_sync_settings;";
    private static readonly DateTimeOffset Initial = new(2024, 1, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly InitialDay = new(2024, 1, 1);

    public static IEnumerable<(string Name, Action Run)> All()
    {
        yield return ("Automatic crypto import is opt-in, backfills separate venues and catches up after restart", () => InDirectory(BackfillAndCatchUp));
        yield return ("Automatic crypto import preserves Bitstamp progress and provider cooldown across restart", () => InDirectory(RateLimit));
        yield return ("Automatic crypto import retries recoverable Kraken gaps and reports dates outside retention", () => InDirectory(Gaps));
        yield return ("Automatic crypto import rejects wrong markets and non-UTC timestamps and does not backfill open candles", () => InDirectory(InvalidData));
        yield return ("Automatic crypto import cannot commit after consent is revoked or blend with manual CSV", () => InDirectory(Revoke));
        yield return ("Crypto schema 26 migrates manual history and requires fresh network consent after restore", () => InDirectory(Backups));
    }

    private static void BackfillAndCatchUp(string directory)
    {
        var clock = new TestClock(Initial);
        var handler = new ExchangeHandler(clock);
        using (var app = new Fixture(directory, clock, handler, initialize: true))
        {
            app.Run(); Equal(0, handler.Calls.Count);
            Throws<InvalidOperationException>(() => app.Auth.SetSyncEnabledAsync(true).GetAwaiter().GetResult());
            app.Auth.SetEnabledAsync(true).GetAwaiter().GetResult();
            app.Run(); Equal(0, handler.Calls.Count);
            app.Auth.SetSyncEnabledAsync(true).GetAwaiter().GetResult();
            app.Run();
            Equal(8, handler.BitstampCalls.Count()); Equal(2, handler.KrakenCalls.Count());
            Equal(4, app.Auth.CatalogAsync().GetAwaiter().GetResult()!.Series.Length);
            foreach (var report in app.Settings.Reports)
            {
                Equal(CryptoSyncStatus.Current, report.Status); Equal(InitialDay.AddDays(-1), report.Latest); Equal(0, report.MissingDays);
                var chart = app.Auth.RunAsync(new(report.Series, CryptoWindow.Exploration, null, null)).GetAwaiter().GetResult().Chart;
                var bitstamp = report.Series.Source == CryptoFeeds.Bitstamp;
                Equal(bitstamp ? CryptoFeeds.BitstampFirstDay(report.Series.Pair) : InitialDay.AddDays(-719), chart[0].Day);
                Equal(bitstamp ? 100m : 200m, chart[^1].Close);
                Equal(bitstamp ? 1m : 4m, chart[^1].Volume);
                Equal(InitialDay.AddDays(-1), chart[^1].Day);
                if (!bitstamp) Equal(719, chart.Length);
            }
            app.Run(); Equal(10, handler.Calls.Count);
        }

        using var restarted = new Fixture(directory, clock, handler);
        True(restarted.Settings.AutomaticEnabled);
        clock.Now = Initial.UtcDateTime.Date.AddDays(1).AddMinutes(14);
        restarted.Run(); Equal(10, handler.Calls.Count);
        clock.Now = Initial.UtcDateTime.Date.AddDays(1).AddMinutes(15);
        restarted.Run(); Equal(12, handler.Calls.Count);
        True(handler.KrakenCalls.Skip(2).All(uri => QueryHelpers.ParseQuery(uri.Query)["since"] == (Unix(InitialDay) - 1).ToString(CultureInfo.InvariantCulture)));
        clock.Now = Initial.AddDays(7);
        restarted.Run(); Equal(14, handler.Calls.Count);
        Equal(8, handler.BitstampCalls.Count());
        foreach (var report in restarted.Settings.Reports.Where(r => r.Series.Source == CryptoFeeds.Kraken))
        {
            Equal(InitialDay.AddDays(6), report.Latest); Equal(0, report.MissingDays);
            var replay = restarted.Auth.RunAsync(new(report.Series, CryptoWindow.Exploration, null, null)).GetAwaiter().GetResult();
            Equal(726, replay.Chart.Length);
            Equal(726, replay.Chart.Select(c => c.Day).Distinct().Count());
        }
        restarted.Run(); Equal(14, handler.Calls.Count);
    }

    private static void RateLimit(string directory)
    {
        var clock = new TestClock(Initial);
        var handler = new ExchangeHandler(clock);
        var attempts = 0;
        handler.Override = uri =>
        {
            if (uri.Host == "www.bitstamp.net" && ++attempts == 2)
                return new(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromHours(2)) } };
            return null;
        };
        using (var fixture = new Fixture(directory, clock, handler, initialize: true))
        {
            fixture.Enable(); fixture.Run();
            Equal(2, handler.BitstampCalls.Count()); Equal(2, handler.KrakenCalls.Count());
            var btc = fixture.Report(CryptoFeeds.Bitstamp, CryptoPair.BtcUsd);
            Equal(CryptoSyncStatus.RateLimited, btc.Status); Equal(Initial.AddHours(2), btc.NextAttempt);
            Equal(CryptoFeeds.BitstampFirstDay(CryptoPair.BtcUsd).AddDays(999), btc.Latest);
            Equal(CryptoSyncStatus.Pending, fixture.Report(CryptoFeeds.Bitstamp, CryptoPair.EthUsd).Status);
        }
        using var app = new Fixture(directory, clock, handler);
        clock.Now = Initial.AddHours(1); app.Run(); Equal(2, handler.BitstampCalls.Count());
        clock.Now = Initial.AddHours(2); app.Run();
        Equal(handler.BitstampCalls.ElementAt(1).Query, handler.BitstampCalls.ElementAt(2).Query);
        Equal(9, handler.BitstampCalls.Count());
        Equal(CryptoSyncStatus.Current, app.Report(CryptoFeeds.Bitstamp, CryptoPair.BtcUsd).Status);
        Equal(CryptoSyncStatus.Current, app.Report(CryptoFeeds.Bitstamp, CryptoPair.EthUsd).Status);
    }

    private static void Gaps(string directory)
    {
        var clock = new TestClock(Initial);
        var handler = new ExchangeHandler(clock);
        var missed = InitialDay.AddDays(-5);
        handler.Omit = (uri, day) => uri.Host == "api.kraken.com" && day == missed;
        using var app = new Fixture(directory, clock, handler, initialize: true);
        app.Enable(); app.Run();
        var btc = app.Report(CryptoFeeds.Kraken, CryptoPair.BtcUsd);
        Equal(InitialDay.AddDays(-1), btc.Latest); Equal(CryptoSyncStatus.Incomplete, btc.Status); Equal(1, btc.MissingDays);
        clock.Now = Initial.AddHours(1); handler.Omit = null; app.Run();
        Equal(CryptoSyncStatus.Current, app.Report(CryptoFeeds.Kraken, CryptoPair.BtcUsd).Status);
        True(handler.KrakenCalls.Skip(2).All(uri => QueryHelpers.ParseQuery(uri.Query)["since"] == (Unix(missed) - 1).ToString(CultureInfo.InvariantCulture)));

        clock.Now = Initial.AddDays(722); app.Run();
        btc = app.Report(CryptoFeeds.Kraken, CryptoPair.BtcUsd);
        Equal(InitialDay.AddDays(721), btc.Latest); Equal(3, btc.BeyondWindowDays); Equal(3, btc.MissingDays);
        Equal(CryptoSyncStatus.OutsideKrakenHistory, btc.Status);
        Equal(clock.Now, btc.LastSuccess);
        clock.Now = clock.Now.AddHours(1); app.Run(); Equal(6, handler.KrakenCalls.Count());
    }

    private static void InvalidData(string directory)
    {
        var clock = new TestClock(Initial);
        var handler = new ExchangeHandler(clock);
        handler.Override = uri =>
        {
            if (uri.AbsolutePath.Contains("btcusd")) return Json(new { data = new { pair = "BTC/USDT", ohlc = Array.Empty<object>() } });
            if (uri.Query.Contains("XBTUSD")) return Json(new { error = Array.Empty<string>(), result = new { XXBTZUSD = new[] { new object[] { Unix(InitialDay.AddDays(-1)) + 1, "1", "1", "1", "1", "1", "4", 1 } } } });
            return null;
        };
        using var app = new Fixture(directory, clock, handler, initialize: true);
        app.Enable(); app.Run();
        foreach (var btc in app.Settings.Reports.Where(r => r.Series.Pair == CryptoPair.BtcUsd))
        { Equal(CryptoSyncStatus.InvalidResponse, btc.Status); Equal(null, btc.Latest); }
        foreach (var eth in app.Settings.Reports.Where(r => r.Series.Pair == CryptoPair.EthUsd))
        { Equal(CryptoSyncStatus.Current, eth.Status); Equal(InitialDay.AddDays(-1), eth.Latest); }
    }

    private static void Revoke(string directory)
    {
        var clock = new TestClock(Initial);
        var handler = new ExchangeHandler(clock);
        using var app = new Fixture(directory, clock, handler, initialize: true);
        app.Enable();
        using var csv = new MemoryStream(Encoding.UTF8.GetBytes("date,open,high,low,close,volume\n2023-01-01,10,12,9,11,"));
        Throws<InvalidDataException>(() => app.Auth.ReviewAsync(CryptoFeeds.Series[0], csv, CancellationToken.None).GetAwaiter().GetResult());
        handler.Override = _ => { app.Auth.SetEnabledAsync(false).GetAwaiter().GetResult(); return null; };
        app.Run(); Equal(1, handler.Calls.Count);
        True(!app.Settings.AutomaticEnabled);
        True(app.Settings.Reports.All(r => r.Latest == null));
        app.Auth.SetEnabledAsync(true).GetAwaiter().GetResult(); app.Run(); Equal(1, handler.Calls.Count);
    }

    private static void Backups(string directory)
    {
        var source = new SqliteHouseholdStore(Path.Combine(directory, "schema25.db"));
        source.SetCryptoEnabled(true);
        var manual = new CryptoSeries("kraken", CryptoPair.BtcUsd);
        Equal(1, source.ImportCrypto(manual, new([new(2, new(InitialDay.AddDays(-1), 2, 2, 2, 2, 0))], [])));
        using (var connection = new SqliteConnection($"Data Source={source.DatabasePath};Pooling=False"))
        {
            connection.Open(); using var cmd = connection.CreateCommand(); cmd.CommandText = RemoveSchema26Tables + "PRAGMA user_version=25;"; cmd.ExecuteNonQuery();
        }
        source = new SqliteHouseholdStore(source.DatabasePath, allowCreate: false);
        Equal(manual, source.ReadCryptoCatalog().Series.Single());
        True(!source.ReadCryptoSyncSettings().AutomaticEnabled);
        var old = Directory.GetFiles(directory, $"*.voor-versie-{SqliteHouseholdStore.SchemaVersion}-*.db").Single();

        var now = Initial;
        var target = InitialDay.AddDays(-1);
        var feed = new CryptoSeries(CryptoFeeds.Kraken, CryptoPair.BtcUsd);
        source.SetCryptoSyncEnabled(true);
        var plan = source.PlanCryptoSync(feed, now, target)!;
        source.CompleteCryptoSync(plan, [new(target, 4, 4, 4, 4, 0)], now, now.AddDays(1), null);
        var backup = Path.Combine(directory, "backup.db"); source.Backup(backup);

        var restored = new SqliteHouseholdStore(Path.Combine(directory, "restored.db"));
        restored.Restore(backup);
        var status = restored.ReadCryptoSyncSettings();
        True(status.MonitorEnabled); True(!status.AutomaticEnabled);
        Equal(target, status.Reports.Single(r => r.Series == feed).Latest);
        Equal(2, restored.ReadCryptoCatalog().Series.Length);
        restored.Restore(old);
        Equal(manual, restored.ReadCryptoCatalog().Series.Single());
        True(restored.ReadCryptoSyncSettings().Reports.All(r => r.Latest == null));
    }

    private sealed class TestClock(DateTimeOffset initial) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = initial;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class TestAuth(ClaimsPrincipal principal) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(principal));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly AdministrationCoordinator _coordinator;
        private readonly CryptoFeedClient _client;
        private readonly CryptoSyncService _service;
        internal CryptoAdministration Auth { get; }
        internal CryptoSyncSettings Settings => Auth.SyncSettingsAsync().GetAwaiter().GetResult();

        internal Fixture(string directory, TestClock clock, ExchangeHandler handler, bool initialize = false)
        {
            _coordinator = new AdministrationCoordinator(directory, initialize);
            var sessions = new WebsiteSessions(new() { Enabled = true }, new() { DataDirectory = directory, EditorToken = "test-editor", ReaderToken = "test-reader" });
            Auth = new(_coordinator, new TestAuth(sessions.Create(false)), sessions);
            _client = new(new HttpClient(handler, disposeHandler: false));
            _service = new(_coordinator, _client, clock);
        }

        internal void Enable() { Auth.SetEnabledAsync(true).GetAwaiter().GetResult(); Auth.SetSyncEnabledAsync(true).GetAwaiter().GetResult(); }
        internal void Run() => _service.RunCycleAsync(CancellationToken.None).GetAwaiter().GetResult();
        internal CryptoSyncReport Report(string source, CryptoPair pair) => Settings.Reports.Single(r => r.Series == new CryptoSeries(source, pair));
        public void Dispose() { _service.Dispose(); _client.Dispose(); _coordinator.Dispose(); }
    }

    private sealed class ExchangeHandler(TestClock clock) : HttpMessageHandler
    {
        internal List<Uri> Calls { get; } = [];
        internal IEnumerable<Uri> BitstampCalls => Calls.Where(uri => uri.Host == "www.bitstamp.net");
        internal IEnumerable<Uri> KrakenCalls => Calls.Where(uri => uri.Host == "api.kraken.com");
        internal Func<Uri, HttpResponseMessage?>? Override { get; set; }
        internal Func<Uri, DateOnly, bool>? Omit { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Equal(HttpMethod.Get, request.Method); True(request.Headers.Authorization == null); True(request.Content == null);
            var uri = request.RequestUri!;
            Calls.Add(uri);
            if (Override?.Invoke(uri) is { } replacement) return Task.FromResult(replacement);
            var query = QueryHelpers.ParseQuery(uri.Query);
            var today = DateOnly.FromDateTime(clock.Now.UtcDateTime);
            bool Included(DateOnly day) => Omit?.Invoke(uri, day) != true;
            if (uri.Host == "www.bitstamp.net")
            {
                Equal("86400", query["step"].ToString()); Equal("true", query["exclude_current_candle"].ToString());
                var days = int.Parse(query["limit"].ToString(), CultureInfo.InvariantCulture);
                True(days is > 0 and <= 1000);
                var last = Day(long.Parse(query["end"].ToString(), CultureInfo.InvariantCulture));
                True(last < today);
                var btc = uri.AbsolutePath.Contains("btcusd");
                var bars = Enumerable.Range(0, days).Select(i => last.AddDays(i + 1 - days)).Where(Included)
                    .Select(d => new { timestamp = Unix(d).ToString(CultureInfo.InvariantCulture), open = "100", high = "101", low = "99", close = "100", volume = "1" });
                return Task.FromResult(Json(new { data = new { pair = btc ? "BTC/USD" : "ETH/USD", ohlc = bars } }));
            }
            Equal("api.kraken.com", uri.Host); Equal("1440", query["interval"].ToString());
            var start = Day(long.Parse(query["since"].ToString(), CultureInfo.InvariantCulture) + 1);
            True(start >= today.AddDays(-719));
            var key = query["pair"].ToString() == "XBTUSD" ? "XXBTZUSD" : "XETHZUSD";
            var candles = Enumerable.Range(0, today.DayNumber - start.DayNumber + 1).Select(i => start.AddDays(i)).Where(Included)
                .Select(d => new object[] { Unix(d), "200", "201", "199", "200", "200", "4", 1 });
            return Task.FromResult(Json(new { error = Array.Empty<string>(), result = new Dictionary<string, object> { [key] = candles, ["last"] = Unix(today) } }));
        }
    }

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    private static long Unix(DateOnly day) => new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeSeconds();
    private static DateOnly Day(long seconds) => DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime);
    private static void InDirectory(Action<string> run)
    {
        var dir = Directory.CreateTempSubdirectory("huishoudboek-crypto-sync-");
        try { run(dir.FullName); }
        finally { dir.Delete(recursive: true); }
    }
    private static void Equal<T>(T expected, T actual)
    { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"Expected {expected}, got {actual}."); }
    private static void True(bool value) => Equal(true, value);
    private static void Throws<T>(Action run) where T : Exception
    { try { run(); } catch (T) { return; } throw new Exception($"Expected {typeof(T).Name}."); }
}
