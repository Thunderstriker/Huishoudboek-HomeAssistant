namespace Huishoudboek.Core;

public sealed record SavedSpendingForecast(Guid CategoryId, string Name, decimal Amount, decimal? LearnedAmount, int LearningSamples);
public enum CalendarTimingRule { ConfiguredDate, PreviousWeekday, NextWeekday, LastWeekday, UsualOffset }
public sealed record SavedPaymentForecast(Guid PaymentId, string Name, decimal Amount, int MatchWindowDays,
    DateOnly CapturedOn, DateOnly? LearnedDate, decimal? LearnedAmount, int LearningSamples, CalendarTimingRule? TimingRule);
public sealed record SavedCalendarDay(Guid AccountId, DateOnly Date, DateOnly CapturedOn,
    IReadOnlyList<SavedSpendingForecast> Spending, IReadOnlyList<SavedPaymentForecast> Payments);
public sealed record CalendarForecastHistory(DateOnly? FirstDate, IReadOnlyList<SavedCalendarDay> Days);

public sealed record CalendarPurchase(Guid TransactionId, DateOnly BookingDate, decimal Amount);
public enum CalendarOutcome { AwaitingBankData, UncertainDate, CategoryUnavailable, Recorded, NoneFound, NeedsReview }
public sealed record SpendingComparison(SavedSpendingForecast Forecast, DateOnly Date, CalendarOutcome Outcome,
    IReadOnlyList<CalendarPurchase> Purchases)
{
    public decimal Actual => Purchases.Sum(p => p.Amount);
    public bool Settled => Outcome == CalendarOutcome.Recorded;
}
public sealed record PaymentComparison(SavedPaymentForecast Forecast, DateOnly Date, CalendarOutcome Outcome, Transaction? Actual);

public sealed record SpendingAccuracy(string Name, int Days, decimal Expected, decimal Actual,
    int ScoredDays, decimal? BaselineError, decimal? LearnedError);
public sealed record IncomeAccuracy(int ScoredOccurrences, decimal BaselineDays, decimal LearnedDays,
    decimal BaselineAmount, decimal LearnedAmount);
public sealed record IncomeReview(int Count, decimal AverageDelay, decimal Expected, decimal Actual, IncomeAccuracy? Accuracy);

public sealed class CalendarMonthReview
{
    public IReadOnlyDictionary<DateOnly, SavedCalendarDay> SavedDays { get; }
    public ILookup<DateOnly, SpendingComparison> Spending { get; }
    public ILookup<DateOnly, PaymentComparison> Payments { get; }
    public IReadOnlyList<SpendingAccuracy> SpendingScores { get; }
    public IncomeReview? Income { get; }

    public CalendarMonthReview(HouseholdData data, Account account, DateOnly month, DateOnly today, IEnumerable<SavedCalendarDay> days)
    {
        var saved = days.Where(d => d.AccountId == account.Id && d.CapturedOn <= today && d.Date >= account.OpeningDate).ToList();
        SavedDays = saved.Where(d => d.Date.Year == month.Year && d.Date.Month == month.Month).ToDictionary(d => d.Date);
        var categories = SavedDays.Values.SelectMany(d => d.Spending).Select(s => s.CategoryId).ToHashSet();
        var actuals = new CalendarActuals(data, account, today, categories);
        var spending = SavedDays.Values.Where(d => d.Date <= today).SelectMany(d => d.Spending.Select(s => actuals.Compare(d.Date, s))).ToList();
        Spending = spending.Where(s => s.Forecast.Amount > 0 || s.Actual > 0 || s.Forecast.LearnedAmount > 0).ToLookup(s => s.Date);
        SpendingScores = spending.Where(s => s.Settled).GroupBy(s => s.Forecast.CategoryId).Select(g =>
        {
            var scored = g.Where(s => s.Forecast.LearnedAmount != null).ToList();
            return new SpendingAccuracy(g.MaxBy(s => s.Date)!.Forecast.Name, g.Count(), g.Sum(s => s.Forecast.Amount), g.Sum(s => s.Actual),
                scored.Count, scored.Count == 0 ? null : scored.Average(s => Math.Abs(s.Actual - s.Forecast.Amount)),
                scored.Count == 0 ? null : scored.Average(s => Math.Abs(s.Actual - s.Forecast.LearnedAmount!.Value)));
        }).Where(s => s.Actual > 0 || s.Expected > 0 || s.LearnedError > 0).OrderBy(s => s.Name).ToList();

        var candidates = saved.Any(d => d.Date <= today && d.Payments.Count > 0)
            ? RecurringSchedule.Candidates(data, today).Where(c => c.Payment.AccountId == account.Id).Select(c => (c.Payment.Id, c.DueDate)).ToHashSet()
            : [];
        var payments = saved.SelectMany(d => d.Payments.Where(p => p.CapturedOn <= today)
            .Select(p => actuals.Compare(d.Date, p, candidates))).ToList();
        Payments = payments.SelectMany(p => p.Actual is { } t && t.Date != p.Date
            ? new[] { (Day: p.Date, Payment: p), (Day: t.Date, Payment: p) }
            : [(Day: p.Date, Payment: p)]).ToLookup(p => p.Day, p => p.Payment);
        var linkedIncome = payments.Where(p => SavedDays.ContainsKey(p.Date) && p.Forecast.Amount > 0 && p.Actual != null).ToList();
        var scoredPayments = linkedIncome.Where(p => p.Forecast.LearnedDate != null && p.Forecast.LearnedAmount != null).ToList();
        IncomeAccuracy? accuracy = null;
        if (scoredPayments.Count > 0)
            accuracy = new(scoredPayments.Count, scoredPayments.Average(p => (decimal)Math.Abs(p.Actual!.Date.DayNumber - p.Date.DayNumber)),
                scoredPayments.Average(p => (decimal)Math.Abs(p.Actual!.Date.DayNumber - p.Forecast.LearnedDate!.Value.DayNumber)),
                scoredPayments.Average(p => Math.Abs(p.Actual!.Amount - p.Forecast.Amount)),
                scoredPayments.Average(p => Math.Abs(p.Actual!.Amount - p.Forecast.LearnedAmount!.Value)));
        if (linkedIncome.Count > 0)
            Income = new(linkedIncome.Count, linkedIncome.Average(p => (decimal)(p.Actual!.Date.DayNumber - p.Date.DayNumber)),
                linkedIncome.Sum(p => p.Forecast.Amount), linkedIncome.Sum(p => p.Actual!.Amount), accuracy);
    }
}

/// <summary>Account-local outcomes derived from the current books. Corrections can change outcomes, never the saved forecasts.</summary>
public sealed class CalendarActuals
{
    private readonly Account _account;
    private readonly DateOnly _today;
    private readonly List<StatementPeriod> _coverage = [];
    private readonly HashSet<Guid> _eligibleCategories;
    private readonly ILookup<(Guid Category, DateOnly Day), CalendarPurchase> _purchases;
    private readonly ILookup<Guid, DateOnly> _unknownDates;
    private readonly ILookup<(Guid Payment, DateOnly Due), Transaction> _payments;

    public CalendarActuals(HouseholdData data, Account account, DateOnly today, IReadOnlySet<Guid> categories)
    {
        _account = account;
        _today = today;
        _eligibleCategories = data.Categories.Where(c => categories.Contains(c.Id) && SpendingForecast.Eligible(c)).Select(c => c.Id).ToHashSet();
        foreach (var period in BankImportCoverage.ConfirmedPeriods(data, account.Id).OrderBy(p => p.From))
        {
            var from = period.From < account.OpeningDate ? account.OpeningDate : period.From;
            var through = period.Through > today ? today : period.Through;
            if (through < from) continue;
            if (_coverage.Count == 0 || from.DayNumber > _coverage[^1].Through.DayNumber + 1)
                _coverage.Add(new(from, through));
            else if (through > _coverage[^1].Through)
                _coverage[^1] = _coverage[^1] with { Through = through };
        }

        var lines = SpendingLearning.VariableLines(data, account.Id, _eligibleCategories).Where(l => l.Transaction.Date <= today)
            .GroupBy(l => l.Transaction.Id).Select(g => (Transaction: g.First().Transaction, Lines: g,
                Date: SpendingLearning.PurchaseDate(data, g.First().Transaction).Date)).ToList();
        _purchases = lines.Where(e => e.Date >= account.OpeningDate)
            .SelectMany(e => e.Lines.GroupBy(l => l.CategoryId!.Value).Select(g => (g.Key, Day: e.Date!.Value,
                Purchase: new CalendarPurchase(e.Transaction.Id, e.Transaction.Date, g.Sum(l => l.TypicalSpending)))))
            .ToLookup(e => (e.Key, e.Day), e => e.Purchase);
        _unknownDates = lines.Where(e => e.Date == null || e.Date < account.OpeningDate)
            .SelectMany(e => e.Lines.Select(l => (Category: l.CategoryId!.Value, e.Transaction.Date)))
            .Distinct().ToLookup(e => e.Category, e => e.Date);
        _payments = LinkedPayments(data, account.Id).Where(p => p.Transaction.Date <= today)
            .ToLookup(p => (p.PaymentId, p.Due), p => p.Transaction);
    }

    public DateOnly? FirstCovered => _coverage.Select(p => (DateOnly?)p.From).FirstOrDefault();
    public bool Covers(DateOnly from, DateOnly through) => _coverage.Any(p => p.From <= from && p.Through >= through);

    public static IEnumerable<(Guid PaymentId, DateOnly Due, Transaction Transaction)> LinkedPayments(HouseholdData data, Guid accountId)
    {
        var plans = data.RecurringPayments.Where(p => p.AccountId == accountId).ToDictionary(p => p.Id);
        foreach (var transaction in data.Transactions.Where(t => t.AccountId == accountId && t.RecurringPaymentId != null))
            if (plans.TryGetValue(transaction.RecurringPaymentId!.Value, out var plan))
                yield return (plan.Id, RecurringSchedule.LinkedDate(plan, transaction), transaction);
    }

    public IEnumerable<(DateOnly Date, decimal Amount)> SpendingObservations(Guid category)
    {
        // Rolling a model forward uses all completed, unambiguous days, including quiet days.
        var unknown = _unknownDates[category].SelectMany(b => Enumerable.Range(0, SpendingLearning.BookingWindowDays + 1)
            .Where(i => i <= b.DayNumber).Select(i => b.AddDays(-i))).ToHashSet();
        foreach (var period in _coverage)
            for (var day = period.From.DayNumber; day <= period.Through.DayNumber - SpendingLearning.BookingWindowDays; day++)
            {
                var date = DateOnly.FromDayNumber(day);
                if (!unknown.Contains(date)) yield return (date, _purchases[(category, date)].Sum(p => p.Amount));
            }
    }

    public SpendingComparison Compare(DateOnly date, SavedSpendingForecast forecast)
    {
        var through = date.AddDays(SpendingLearning.BookingWindowDays);
        var outcome = !_eligibleCategories.Contains(forecast.CategoryId) ? CalendarOutcome.CategoryUnavailable :
            !Covers(date, through) ? CalendarOutcome.AwaitingBankData :
            _unknownDates[forecast.CategoryId].Any(d => d >= date && d <= through) ? CalendarOutcome.UncertainDate : CalendarOutcome.Recorded;
        return new(forecast, date, outcome, _purchases[(forecast.CategoryId, date)].ToArray());
    }

    public PaymentComparison Compare(DateOnly due, SavedPaymentForecast forecast, IReadOnlySet<(Guid PaymentId, DateOnly Due)> candidates)
    {
        var matches = _payments[(forecast.PaymentId, due)].Where(t => Math.Sign(t.Amount) == Math.Sign(forecast.Amount)).ToList();
        if (matches.Count == 1) return new(forecast, due, CalendarOutcome.Recorded, matches[0]);
        if (matches.Count > 1 || candidates.Contains((forecast.PaymentId, due))) return new(forecast, due, CalendarOutcome.NeedsReview, null);
        var from = DateOnly.FromDayNumber(Math.Max(_account.OpeningDate.DayNumber, due.DayNumber - forecast.MatchWindowDays));
        var through = due.AddDays(forecast.MatchWindowDays);
        return new(forecast, due, through <= _today && Covers(from, through)
            ? CalendarOutcome.NoneFound : CalendarOutcome.AwaitingBankData, null);
    }

    public IEnumerable<(DateOnly Due, Transaction Transaction)> PaymentObservations(Guid paymentId) => _payments
        .Where(g => g.Key.Payment == paymentId && g.Count() == 1)
        .Select(g => (g.Key.Due, g.Single())).OrderBy(x => x.Due);
}
