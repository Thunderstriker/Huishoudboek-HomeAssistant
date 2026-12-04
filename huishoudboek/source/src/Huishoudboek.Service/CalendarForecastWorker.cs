using Huishoudboek.Core;

namespace Huishoudboek.Service;

public sealed partial class AdministrationCoordinator
{
    public CalendarForecastHistory CalendarForecasts(Guid accountId, DateOnly month, DateOnly today)
    {
        lock (_gate)
        {
            if (!_data.Accounts.Any(a => a.Id == accountId && a.Kind == AccountKind.Current)) return new(null, []);
            var through = month.AddMonths(1).AddDays(-1);
            var related = CalendarActuals.LinkedPayments(_data, accountId)
                .Where(e => e.Transaction.Date >= month && e.Transaction.Date <= through && e.Transaction.Date <= today)
                .Select(e => e.Due);
            return _store.LoadCalendarForecasts(accountId, month, through, related);
        }
    }

    internal string? CaptureCalendarForecasts(DateOnly today, string? capturedRevision)
    {
        HouseholdData data;
        string revision;
        lock (_gate)
        {
            if (_revision == capturedRevision) return capturedRevision;
            // The coordinator replaces _data atomically after a save. Calculate on the old, immutable view.
            data = _data;
            revision = _revision;
        }
        var days = AdaptiveCalendarForecast.Capture(data, today);
        var known = days.Select(d => d.AccountId).Distinct().SelectMany(id => CalendarActuals.LinkedPayments(data, id)
            .Select(p => (id, p.Due, p.PaymentId))).ToHashSet();
        lock (_gate)
        {
            if (_revision != revision) return null;
            _store.SaveCalendarForecasts(days, known);
            return revision;
        }
    }
}

public sealed class CalendarForecastWorker(AdministrationCoordinator administration, ILogger<CalendarForecastWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        DateOnly lastDate = default;
        string? revision = null;
        do
        {
            var today = DateOnly.FromDateTime(DateTime.Today);
            try
            {
                revision = administration.CaptureCalendarForecasts(today, today == lastDate ? revision : null);
                lastDate = today;
            }
            catch (Exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("De kalenderraming kon niet worden bewaard. De service probeert het opnieuw.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
