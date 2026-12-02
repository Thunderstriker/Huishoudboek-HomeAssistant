using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Huishoudboek.Core;
using Huishoudboek.Infrastructure;
using Huishoudboek.Service;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Data.Sqlite;

internal static class CryptoTests
{
    internal const string RemoveSchema25Tables = CryptoSyncTests.RemoveSchema26Tables + "DROP TABLE crypto_candles; DROP TABLE crypto_runs; DROP TABLE crypto_settings;";
    private static readonly DateOnly Start = new(2024, 1, 1); // Monday
    private static readonly CryptoSeries Btc = new("venue", CryptoPair.BtcUsd);
    private static readonly CryptoSeries Eth = new("venue", CryptoPair.EthUsd);
    private static readonly CryptoReplayRequest Request = new(Btc, CryptoWindow.Exploration, null, null);
    private static readonly DateTimeOffset Now = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static IEnumerable<(string Name, Action Run)> All()
    {
        yield return ("Crypto CSV reports bad rows, duplicates, conflicts, unfinished days and volume availability", Csv);
        yield return ("Crypto rollups require closed, complete Monday weeks and UTC calendar months", Rollups);
        yield return ("Crypto outlook shows conditional zone timing only with confirmed, aligned weekly swings", TrendOutlook);
        yield return ("Crypto outlook skips mixed trends, gaps and unreachable or already reached zones", TrendWithoutTiming);
        yield return ("Crypto replay distinguishes warm-up, setups, confirmations and mixed evidence", Reversals);
        yield return ("Crypto replay keeps earlier signals unchanged when future candles arrive", PointInTime);
        yield return ("Crypto setups invalidate, expire and cannot confirm across data gaps", Invalidation);
        yield return ("Crypto evaluations distinguish adverse excursions, gaps, immature outcomes and cutoff dates", Outcomes);
        yield return ("Crypto store persists opt-in, immutable history, revision-pinned replay and backup data", Storage);
        yield return ("Crypto schema 25 upgrades and restores schema 24 with the monitor off", Migration);
        yield return ("Crypto service rejects unauthenticated, disabled, stale and revoked operations", Access);
    }

    private static void Csv()
    {
        var parsed = Read("""
            date,open,high,low,close,volume
            2024-01-03,10,12,9,11,0
            2024-01-01,10,12,9,11,
            2024-01-01,10.00,12,9,11,
            2024-01-02,10,12,9,11,12.5
            2024-01-02,10,12,9,10,12.5
            2024-01-05,10,9,8,11,12.5
            bad,10,12,9,10,12.5
            2024-01-08,10,12,9,10,12.5
            2024-01-09,10,12,9,10,12.5
            2024-01-06T00:00:00Z,10,12,9,10,12.5
            2024-01-07,10,12,9,10,0.000000001
            """, Start.AddDays(7));
        Equal(2, parsed.Rows.Length);
        Equal(null, parsed.Rows[0].Candle.Volume);
        Equal(0m, parsed.Rows[1].Candle.Volume);
        Equal(new CryptoGap(Start.AddDays(1), Start.AddDays(1)), CryptoCoverage.Of(parsed.Rows.Select(r => r.Candle).ToArray()).Gaps.Single());
        Equal(1, parsed.Issues.Count(i => i.Kind == CryptoImportIssueKind.Duplicate));
        Equal(2, parsed.Issues.Count(i => i.Kind == CryptoImportIssueKind.FileConflict));
        Equal(2, parsed.Issues.Count(i => i.Kind == CryptoImportIssueKind.Unfinished));
        Equal(4, parsed.Issues.Count(i => i.Kind == CryptoImportIssueKind.Invalid));
        Throws<InvalidDataException>(() => Read("time,price\n2024-01-01,12", Start.AddDays(7)));
    }

    private static void Rollups()
    {
        var bars = Enumerable.Range(0, 62).Select(i => Bar(i, 100 + i, volume: i == 22 ? null : 0)).ToArray();
        Equal(0, CryptoMarket.Rollup(bars, Start.AddDays(5), false).Length);
        var week = CryptoMarket.Rollup(bars, Start.AddDays(6), false).Single();
        Equal(Start.AddDays(6), week.Day); Equal(100m, week.Open); Equal(107m, week.High); Equal(99m, week.Low); Equal(106m, week.Close); Equal(0m, week.Volume);
        var jan = CryptoMarket.Rollup(bars, new(2024, 2, 28), true).Single();
        Equal(new DateOnly(2024, 1, 31), jan.Day); Equal(null, jan.Volume);
        var months = CryptoMarket.Rollup(bars.Where(b => b.Day != new DateOnly(2024, 1, 3)), new(2024, 3, 1), true);
        Equal(new DateOnly(2024, 2, 29), months.Single().Day);
        Equal(0, CryptoMarket.Rollup(bars.Take(6).Append(bars[5]), Start.AddDays(6), false).Length);
    }

    private static void Reversals()
    {
        var bars = Fixture();
        Equal(0, CryptoReplay.Run(Request, bars[..41], []).EvaluatedDays);
        var bottom = CryptoReplay.Run(Request, bars, []);
        var setup = Find(bottom, CryptoStage.Setup, CryptoDirection.Bottom, 42).Signal;
        Equal(113m, setup.Trigger); True(setup.Invalidation < setup.Close); True(setup.Zone != null);
        True(setup.Evidence.Any(e => e.Kind == CryptoEvidenceKind.Volume && e.Side == CryptoEvidenceSide.Unknown));
        var confirmed = Find(bottom, CryptoStage.Confirmed, CryptoDirection.Bottom, 43).Signal;
        Equal(setup.Day, confirmed.SetupDay); Equal(setup.Invalidation, confirmed.Invalidation); Equal(setup.Zone, confirmed.Zone);
        True(confirmed.Evidence.Any(e => e.Side == CryptoEvidenceSide.Supports));
        True(confirmed.Evidence.Any(e => e.Kind == CryptoEvidenceKind.Volatility && e.Side == CryptoEvidenceSide.Opposes));
        var top = CryptoReplay.Run(Request, Mirror(bars), []);
        Equal(117m, Find(top, CryptoStage.Setup, CryptoDirection.Top, 42).Signal.Trigger);
        Equal(116m, Find(top, CryptoStage.Confirmed, CryptoDirection.Top, 43).Signal.Close);
        var ethRequest = Request with { Series = Eth };
        CryptoEvidence Strength(CryptoCandle[] btc) => Find(CryptoReplay.Run(ethRequest, bars, btc), CryptoStage.Confirmed, CryptoDirection.Bottom, 43)
            .Signal.Evidence.Single(e => e.Kind == CryptoEvidenceKind.RelativeStrength);
        Equal(CryptoEvidenceSide.Unknown, Strength(bars.Where(b => b.Day != Start.AddDays(40)).ToArray()).Side);
        Equal(CryptoEvidenceSide.Neutral, Strength(bars).Side);
    }

    private static void PointInTime()
    {
        var bars = Fixture();
        var full = CryptoReplay.Run(Request, bars, []);
        for (var i = 1; i < bars.Length; i++)
        {
            var prefix = CryptoReplay.Run(Request, bars[..i], []);
            Equal(Json(full.Observations.Where(o => o.Signal.Day <= prefix.Through).Select(o => o.Signal)), Json(prefix.Observations.Select(o => o.Signal)));
        }
        Equal(Json(full), Json(CryptoReplay.Run(Request, bars, [])));
        // A right-hand candle that would have revealed a new swing must not create a setup in the prior week.
        Equal(0, CryptoReplay.Run(Request, bars[..42], []).Observations.Count(o => o.Signal.Strategy == CryptoStrategy.Reversal));
        var window = CryptoReplay.Run(Request with { From = Start.AddDays(43), Through = Start.AddDays(58), Window = CryptoWindow.ForwardTest }, bars, []);
        Equal(Start.AddDays(42), Find(window, CryptoStage.Confirmed, CryptoDirection.Bottom, 43).Signal.SetupDay);
        True(window.Observations.All(o => o.Signal.Day >= window.From));
    }

    private static void Invalidation()
    {
        var bars = Fixture();
        var broken = bars.ToArray(); broken[43] = Bar(43, 92);
        var invalidated = CryptoReplay.Run(Request, broken, []);
        Find(invalidated, CryptoStage.Invalidated, CryptoDirection.Bottom, 43);
        True(!invalidated.Observations.Any(o => o.Signal is { Strategy: CryptoStrategy.Reversal, Stage: CryptoStage.Confirmed } &&
            o.Signal.SetupDay == Start.AddDays(42)));
        var gapped = CryptoReplay.Run(Request, bars.Where(c => c.Day != Start.AddDays(43)).ToArray(), []);
        Find(gapped, CryptoStage.DataGap, CryptoDirection.Bottom, 44);
        var flat = bars[..43].Concat(Enumerable.Range(43, 30).Select(i => Bar(i, 100))).ToArray();
        Find(CryptoReplay.Run(Request, flat, []), CryptoStage.Expired, CryptoDirection.Bottom, 71);
        True(!CryptoReplay.Run(Request, broken, []).Observations.Any(o => o.Signal is { Direction: CryptoDirection.Bottom, Stage: CryptoStage.Setup } &&
            o.Signal.Day > Start.AddDays(42) && o.Signal.Day < Start.AddDays(57)));
    }

    private static void Outcomes()
    {
        var bars = Fixture();
        var complete = Find(CryptoReplay.Run(Request, bars, []), CryptoStage.Confirmed, CryptoDirection.Bottom, 43).Outcomes;
        Equal(CryptoOutcomeState.Complete, complete[0].State); Equal(120m / 114 - 1, complete[0].DirectionalReturn); Equal(1 - 112m / 114, complete[0].AdverseMove);
        Equal(CryptoOutcomeState.AwaitingCandles, complete[2].State);
        var top = Find(CryptoReplay.Run(Request, Mirror(bars), []), CryptoStage.Confirmed, CryptoDirection.Top, 43).Outcomes[0];
        Equal(1 - 110m / 116, top.DirectionalReturn); Equal(118m / 116 - 1, top.AdverseMove);
        var gapped = Find(CryptoReplay.Run(Request, bars.Where(c => c.Day != Start.AddDays(45)).ToArray(), []), CryptoStage.Confirmed, CryptoDirection.Bottom, 43);
        Equal(CryptoOutcomeState.MissingData, gapped.Outcomes[0].State); Equal(null, gapped.Outcomes[0].DirectionalReturn);
        var cut = Find(CryptoReplay.Run(Request with { Through = Start.AddDays(56) }, bars, []), CryptoStage.Confirmed, CryptoDirection.Bottom, 43);
        Equal(CryptoOutcomeState.OutsideWindow, cut.Outcomes[0].State);
        True(CryptoReplay.Run(Request, bars, []).Observations.Any(o => o.Signal.Strategy == CryptoStrategy.Baseline));
    }

    private static void Storage() => InDirectory(dir =>
    {
        var store = new SqliteHouseholdStore(Path.Combine(dir, "source.db"));
        var savedHousehold = Json(store.Load());
        var bars = Fixture();
        True(!store.CryptoEnabled());
        Throws<InvalidOperationException>(() => store.ImportCrypto(Btc, FileOf(bars)));
        Throws<InvalidOperationException>(() => store.ReadCryptoTrend(Btc));
        store.SetCryptoEnabled(true);
        Equal(60, store.ImportCrypto(Btc, FileOf(bars[..60])));
        Equal(0, store.ImportCrypto(Btc, FileOf(bars[..60])));
        var conflict = FileOf([bars[0] with { Volume = 50 }]);
        Equal(CryptoImportIssueKind.StoredConflict, store.ReviewCrypto(Btc, conflict).Issues.Single().Kind);
        Equal(0, store.ImportCrypto(Btc, conflict));
        var first = store.RunCrypto(Request, Now);
        Equal(1L, first.Info.DataRevision);
        Equal(bars[59], store.ReadCryptoTrend(Btc)!.Bars[^1]);
        Equal(first.Info.Id, store.RunCrypto(Request, Now.AddDays(1)).Info.Id);
        Equal(bars.Length - 60, store.ImportCrypto(Btc, FileOf(bars[60..])));
        Equal(bars.Length, store.ImportCrypto(Eth with { Source = "other" }, FileOf(bars)));
        Equal(2, store.ReadCryptoCatalog().Series.Length);
        Equal(bars[^1], store.ReadCryptoTrend(Btc)!.Bars[^1]);
        Equal<CryptoTrendSnapshot?>(null, store.ReadCryptoTrend(Eth));
        Equal(1, store.ReadCryptoCatalog().Runs.Length); // The latest chart does not create a replay.
        var second = store.RunCrypto(Request, Now.AddDays(1));
        Equal(3L, second.Info.DataRevision);
        Equal(Json(first), Json(store.ReadCryptoRun(first.Info.Id)));
        Equal(savedHousehold, Json(store.Load()));
        store.Save(store.Load()); // Normal household saves cannot touch crypto tables.
        store.SetCryptoEnabled(false);
        Throws<InvalidOperationException>(() => store.ReadCryptoRun(first.Info.Id));
        var restarted = new SqliteHouseholdStore(store.DatabasePath, allowCreate: false);
        True(!restarted.CryptoEnabled());
        var backup = Path.Combine(dir, "backup.db"); restarted.Backup(backup);
        var restored = new SqliteHouseholdStore(Path.Combine(dir, "target.db")); restored.Restore(backup);
        True(!restored.CryptoEnabled()); restored.SetCryptoEnabled(true);
        Equal(Json(first), Json(restored.ReadCryptoRun(first.Info.Id)));
        Equal(Json(second), Json(restored.ReadCryptoRun(second.Info.Id)));
    });

    private static void Migration() => InDirectory(dir =>
    {
        var legacy = new SqliteHouseholdStore(Path.Combine(dir, "legacy.db"));
        using (var c = new SqliteConnection($"Data Source={legacy.DatabasePath};Pooling=False"))
        {
            c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = RemoveSchema25Tables + "PRAGMA user_version=24;"; cmd.ExecuteNonQuery();
        }
        var current = new SqliteHouseholdStore(legacy.DatabasePath, allowCreate: false);
        True(!current.CryptoEnabled()); current.SetCryptoEnabled(true);
        current.ImportCrypto(Btc, FileOf(Fixture()));
        var old = Directory.GetFiles(dir, $"*.voor-versie-{SqliteHouseholdStore.SchemaVersion}-*.db").Single();
        current.Restore(old);
        True(!current.CryptoEnabled()); current.SetCryptoEnabled(true);
        Equal(0, current.ReadCryptoCatalog().Series.Length);
    });

    private static void Access() => InDirectory(dir =>
    {
        using var coordinator = new AdministrationCoordinator(dir, initialize: true);
        var sessions = new WebsiteSessions(new() { Enabled = true }, new() { DataDirectory = dir, EditorToken = "test-editor", ReaderToken = "test-reader" });
        var auth = new TestAuthentication();
        var first = new CryptoAdministration(coordinator, auth, sessions);
        var other = new CryptoAdministration(coordinator, auth, sessions);
        Throws<UnauthorizedAccessException>(() => first.SetEnabledAsync(true).GetAwaiter().GetResult());
        Throws<UnauthorizedAccessException>(() => first.TrendAsync(Btc).GetAwaiter().GetResult());
        auth.Principal = sessions.Create(false);
        True(first.CatalogAsync().GetAwaiter().GetResult() == null);
        Throws<InvalidOperationException>(() => first.RunAsync(Request).GetAwaiter().GetResult());
        Throws<InvalidOperationException>(() => first.TrendAsync(Btc).GetAwaiter().GetResult());
        first.SetEnabledAsync(true).GetAwaiter().GetResult();
        Guid Draft(CryptoAdministration adapter)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes("date,open,high,low,close,volume\n2024-01-01,10,12,9,11,"));
            return adapter.ReviewAsync(Btc, stream, CancellationToken.None).GetAwaiter().GetResult().Id;
        }
        var stale = Draft(first);
        Equal(1, other.ImportAsync(Draft(other)).GetAwaiter().GetResult());
        Throws<AdministrationConflictException>(() => first.ImportAsync(stale).GetAwaiter().GetResult());
        sessions.Revoke(auth.Principal);
        Throws<UnauthorizedAccessException>(() => first.RunAsync(Request).GetAwaiter().GetResult());
        Throws<UnauthorizedAccessException>(() => first.TrendAsync(Btc).GetAwaiter().GetResult());
    });

    private sealed class TestAuthentication : AuthenticationStateProvider
    {
        public ClaimsPrincipal Principal { get; set; } = new();
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(Principal));
    }

    private static CryptoCandle[] Fixture()
    {
        var initial = new decimal[] { 110, 100, 116, 115, 108 };
        var decline = new decimal[] { 107, 109, 112, 110, 106, 104, 103 };
        var candles = Enumerable.Range(0, 86).Select(i => Bar(i, i < 35 ? initial[i / 7] : i < 42 ? decline[i - 35] : 120)).ToArray();
        candles[42] = new(Start.AddDays(42), 99, 101, 98, 100, null);
        candles[43] = new(Start.AddDays(43), 100, 115, 99, 114, 100);
        candles[44] = Bar(44, 113);
        return candles;
    }

    private static CryptoCandle[] Mirror(IEnumerable<CryptoCandle> bars) => bars.Select(b =>
        new CryptoCandle(b.Day, 230 - b.Open, 230 - b.Low, 230 - b.High, 230 - b.Close, b.Volume)).ToArray();

    private static CryptoCandle[] TrendFixture(decimal earlySupport = 50, decimal last = 61)
    {
        decimal[] weeks = [earlySupport + 2, earlySupport, earlySupport + 3, 85, 72, 80, 68, 76, 66, last];
        var days = weeks.SelectMany((close, w) => Enumerable.Range(w * 7, 7).Select(i => Bar(i, close))).ToArray();
        days[64] = Bar(64, last + 3);
        days[66] = Bar(66, last - 2);
        return days;
    }

    private static void TrendOutlook()
    {
        var bars = TrendFixture();
        var down = CryptoTrend.Describe(bars)!;
        Equal(CryptoTrendDirection.Falling, down.Direction);
        Equal(-7m / 3, down.WeeklyPace);
        Equal(new CryptoChartPoint(Start.AddDays(55), 77), down.SwingHighs!.To);
        Equal(new CryptoChartPoint(Start.AddDays(48), 67), down.SwingLows!.To);
        Equal(new CryptoChartPoint(Start.AddDays(64), 65), down.BreakAbove);
        Equal(new CryptoChartPoint(Start.AddDays(66), 58), down.BreakBelow);
        Equal(new CryptoZone(47.5m, 50.5m), down.Support);
        Equal(CryptoOutlookStatus.ReachesZone, down.Status);
        Equal(new CryptoScenario(new(Start.AddDays(101), 50.5m), 5), down.Scenario);

        var up = CryptoTrend.Describe(bars.Select(b => new CryptoCandle(b.Day, 140 - b.Open, 140 - b.Low, 140 - b.High, 140 - b.Close, b.Volume)).ToArray())!;
        Equal(CryptoTrendDirection.Rising, up.Direction);
        Equal(new CryptoScenario(new(Start.AddDays(101), 89.5m), 5), up.Scenario);

        var next = CryptoTrend.Describe(bars.Append(Bar(70, 120)).ToArray())!;
        Equal(down.SwingHighs, next.SwingHighs); // Partial weeks do not supply pivots or affect the three-week pace.
        Equal(down.WeeklyPace, next.WeeklyPace);
        Equal(CryptoOutlookStatus.MixedTrend, next.Status); // The latest close already broke the opposite swing.
        Equal<CryptoScenario?>(null, next.Scenario);
    }

    private static void TrendWithoutTiming()
    {
        var bars = TrendFixture();
        Equal<CryptoTrendSnapshot?>(null, CryptoTrend.Describe([]));
        var afterGap = CryptoTrend.Describe(bars.Where(b => b.Day != Start.AddDays(54)).ToArray())!;
        Equal(CryptoOutlookStatus.InsufficientHistory, afterGap.Status);
        Equal<CryptoScenario?>(null, afterGap.Scenario);
        Equal(bars.Length - 1, afterGap.Bars.Length); // The observed chart still shows both sides of the gap.
        Equal(CryptoOutlookStatus.MixedTrend, CryptoTrend.Describe(TrendFixture(last: 67))!.Status);
        Equal(CryptoOutlookStatus.AlreadyInZone, CryptoTrend.Describe(bars.Append(Bar(70, 50)).ToArray())!.Status);
        Equal(CryptoOutlookStatus.NoZone, CryptoTrend.Describe(bars.Append(Bar(70, 45)).ToArray())!.Status);
        var tooFar = CryptoTrend.Describe(TrendFixture(earlySupport: 20))!;
        Equal(CryptoOutlookStatus.BeyondHorizon, tooFar.Status);
        Equal<CryptoScenario?>(null, tooFar.Scenario);
        var longHistory = Enumerable.Range(0, 300).Select(i => Bar(i, 100)).ToArray();
        Equal(CryptoTrend.HistoryDays, CryptoTrend.Describe(longHistory)!.Bars.Length);
    }

    private static CryptoCandle Bar(int index, decimal close, decimal? volume = 100) => new(Start.AddDays(index), close, close + 1, close - 1, close, volume);
    private static CryptoObservation Find(CryptoReplayResult replay, CryptoStage stage, CryptoDirection direction, int day) => replay.Observations.Single(
        o => o.Signal.Strategy == CryptoStrategy.Reversal && o.Signal.Stage == stage && o.Signal.Direction == direction && o.Signal.Day == Start.AddDays(day));
    private static CryptoCsvFile FileOf(IEnumerable<CryptoCandle> bars) => new(bars.Select((c, i) => new CryptoCsvRow(i + 2, c)).ToArray(), []);
    private static CryptoCsvFile Read(string text, DateOnly today)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
        return CryptoCsv.ReadAsync(stream, today).GetAwaiter().GetResult();
    }
    private static string Json<T>(T value) => JsonSerializer.Serialize(value);
    private static void Equal<T>(T expected, T actual)
    { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"Expected {expected}, got {actual}."); }
    private static void True(bool value) => Equal(true, value);
    private static void Throws<T>(Action action) where T : Exception
    { try { action(); } catch (T) { return; } throw new Exception($"Expected {typeof(T).Name}."); }
    private static void InDirectory(Action<string> test)
    {
        var dir = Directory.CreateTempSubdirectory("huishoudboek-crypto-");
        try { test(dir.FullName); }
        finally { dir.Delete(recursive: true); }
    }
}
