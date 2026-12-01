using Huishoudboek.Core;
using Huishoudboek.Infrastructure;

namespace Huishoudboek.Service;

public sealed class CryptoSyncService(AdministrationCoordinator coordinator, CryptoFeedClient feeds, TimeProvider? timeProvider = null) : IDisposable
{
    private static readonly TimeSpan DailyDelay = TimeSpan.FromMinutes(15);
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly SemaphoreSlim _cycle = new(1, 1);

    public async Task RunCycleAsync(CancellationToken token)
    {
        if (!await _cycle.WaitAsync(0, token)) return;
        try
        {
            if (!coordinator.ReadCryptoSyncSettings().AutomaticEnabled) return;
            var krakenRequested = false;
            foreach (var series in CryptoFeeds.Series)
            {
                token.ThrowIfCancellationRequested();
                var now = _clock.GetUtcNow();
                var daily = new DateTimeOffset(now.UtcDateTime.Date.Add(DailyDelay), TimeSpan.Zero);
                var lastClosed = DateOnly.FromDateTime(now.UtcDateTime).AddDays(now < daily ? -2 : -1);
                var nextDaily = now < daily ? daily : daily.AddDays(1);
                if (coordinator.PlanCryptoSync(series, now, lastClosed) is not { } work) continue;

                var plan = work.Plan;
                var requestDays = plan.Missing.Where(day => day >= plan.FetchFrom).ToArray();
                var expected = requestDays.ToHashSet();
                var bars = new List<CryptoCandle>();
                CryptoFeedException? failure = null;
                try
                {
                    if (series.Source == CryptoFeeds.Bitstamp)
                    {
                        for (var start = 0; start < requestDays.Length;)
                        {
                            if (!coordinator.CryptoSyncCurrent(work.Generation)) break;
                            var first = requestDays[start];
                            var last = first;
                            do { last = requestDays[start++]; }
                            while (start < requestDays.Length && requestDays[start].DayNumber - first.DayNumber < CryptoFeeds.BitstampPageSize);
                            var page = await feeds.BitstampAsync(series.Pair, first, last, _clock.GetUtcNow(), token);
                            bars.AddRange(page.Where(b => expected.Contains(b.Day)));
                        }
                    }
                    else if (requestDays.Length > 0)
                    {
                        // Kraken advises one request per second or slower on its public endpoints.
                        if (krakenRequested) await Task.Delay(TimeSpan.FromSeconds(1), token);
                        if (!coordinator.CryptoSyncCurrent(work.Generation)) continue;
                        krakenRequested = true;
                        var page = await feeds.KrakenAsync(series.Pair, requestDays[0], plan.Through, _clock.GetUtcNow(), token);
                        bars.AddRange(page.Where(b => expected.Contains(b.Day)));
                    }
                }
                catch (CryptoFeedException ex) { failure = ex; }
                token.ThrowIfCancellationRequested();
                coordinator.CompleteCryptoSync(work.Generation, plan, bars, _clock.GetUtcNow(), nextDaily, failure?.Status, failure?.RetryAfter);
            }
        }
        finally { _cycle.Release(); }
    }

    public void Dispose() => _cycle.Dispose();
}

internal sealed class CryptoImportWorker(CryptoSyncService service, ILogger<CryptoImportWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            do
            {
                try { await service.RunCycleAsync(stoppingToken); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { logger.LogWarning("Automatische crypto-import kon de lokale gegevens niet verwerken; de taak probeert het opnieuw."); }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
