namespace Huishoudboek.Core;

/// <summary>Prospective forecasts for comparison only. The cash projection remains the baseline.</summary>
public static class AdaptiveCalendarForecast
{
    public const int HorizonDays = 90;
    private const int MinimumSpendingSamples = 6;
    private const int MinimumIncomeSamples = 4;

    public static IReadOnlyList<SavedCalendarDay> Capture(HouseholdData data, DateOnly today)
    {
        var categories = SpendingForecast.CategoryIds(data);
        var categoryNames = categories.ToDictionary(id => id, id => CategoryHierarchy.Path(data, id));
        var end = today.AddDays(HorizonDays);
        return CashFlow.Project(data, today, minimumDays: HorizonDays).Accounts
            .SelectMany(forecast => CaptureAccount(data, forecast, today, end, categories, categoryNames)).ToList();
    }

    private static IEnumerable<SavedCalendarDay> CaptureAccount(HouseholdData data, AccountCashFlow forecast,
        DateOnly today, DateOnly end, IReadOnlySet<Guid> categories, IReadOnlyDictionary<Guid, string> categoryNames)
    {
        var account = forecast.Account;
        var actuals = new CalendarActuals(data, account, today, categories);
        var automatic = forecast.Learning.Patterns.Where(p => p.Preference is { Enabled: true, Weekdays: 0, WeeklyAmount: null })
            .ToDictionary(p => p.CategoryId, p => p.Preference!.Id);
        var adjustments = data.SpendingAdjustments.Select(a => (a.HabitId, a.Date)).ToHashSet();
        var spendingModels = automatic.Keys.ToDictionary(id => id, id => LearnSpending(actuals.SpendingObservations(id)));
        var applied = forecast.ExpectedSpending.Where(e => !e.IsPending).ToDictionary(e => (e.CategoryId, e.Date), e => e.Amount);
        var explicitSpending = SpendingLearning.VariableLines(data, account.Id, categories).Where(l => l.Transaction.Date > today)
            .GroupBy(l => l.Transaction.Id).SelectMany(g =>
            {
                var purchaseDate = SpendingLearning.PurchaseDate(data, g.First().Transaction).Date;
                return g.Select(l => (CategoryId: l.CategoryId!.Value, Date: purchaseDate, Booked: l.Transaction.Date, l.TypicalSpending));
            }).ToList();
        var dated = explicitSpending.Where(e => e.Date > today && e.Date <= end)
            .GroupBy(e => (e.CategoryId, e.Date!.Value)).ToDictionary(g => g.Key, g => g.Sum(e => e.TypicalSpending));
        var undated = explicitSpending.Where(e => e.Date == null).ToLookup(e => e.CategoryId, e => e.Booked);
        var plans = data.RecurringPayments.Where(p => p.AccountId == account.Id).ToDictionary(p => p.Id);
        var incomeModels = plans.Values.Where(p => p.Amount > 0 && p.Frequency != PaymentFrequency.Once &&
            (p.CategoryId == null || data.Categories.Any(c => c.Id == p.CategoryId && SpendingForecast.Eligible(c))))
            .ToDictionary(p => p.Id, p => LearnIncome(actuals.PaymentObservations(p.Id).Where(x => x.Transaction.Amount > 0 && x.Due <= today)));
        var payments = forecast.Events.Where(e => e.Date > today && e.Date <= end && !e.IsUncertain && e.TransactionId == null && e.RecurringPaymentId != null)
            .ToLookup(e => e.DueDate);

        for (var date = today.AddDays(1); date <= end; date = date.AddDays(1))
        {
            var spending = new List<SavedSpendingForecast>();
            foreach (var category in categories)
            {
                var known = dated.GetValueOrDefault((category, date));
                var amount = known + applied.GetValueOrDefault((category, date));
                var model = spendingModels.GetValueOrDefault(category)?.GetValueOrDefault(date.DayOfWeek);
                var comparable = model != null && known == 0 && !adjustments.Contains((automatic[category], date)) &&
                    !undated[category].Any(d => d >= date && d.DayNumber - date.DayNumber <= SpendingLearning.BookingWindowDays);
                spending.Add(new(category, categoryNames[category], amount, comparable ? model!.Amount : null, comparable ? model!.Samples : 0));
            }
            var planned = new List<SavedPaymentForecast>();
            foreach (var payment in payments[date])
            {
                var plan = plans[payment.RecurringPaymentId!.Value];
                var model = incomeModels.GetValueOrDefault(plan.Id);
                var learnedDate = model?.PredictDate(date);
                // A forecast captured after its own target is not a prediction.
                if (learnedDate <= today) model = null;
                planned.Add(new(plan.Id, payment.Name, payment.Amount, plan.MatchWindowDays, today,
                    model == null ? null : learnedDate, model?.Amount, model?.Samples ?? 0, model?.Rule));
            }
            yield return new(account.Id, date, today, spending, planned);
        }
    }

    private sealed record SpendingEstimate(decimal Amount, int Samples);

    private static Dictionary<DayOfWeek, SpendingEstimate> LearnSpending(IEnumerable<(DateOnly Date, decimal Amount)> observations)
    {
        var categoryAmount = new Memory();
        var weekdays = Enum.GetValues<DayOfWeek>().ToDictionary(day => day, _ => (Frequency: new Memory(), Amount: new Memory()));
        foreach (var (date, amount) in observations)
        {
            var weekday = weekdays[date.DayOfWeek];
            weekday.Frequency.Observe(amount > 0 ? 1 : 0);
            if (amount <= 0) continue;
            categoryAmount.ObserveAmount(amount);
            weekday.Amount.ObserveAmount(amount);
        }
        if (categoryAmount.Count < 4) return [];
        return weekdays.Where(w => w.Value.Frequency.Count >= MinimumSpendingSamples).ToDictionary(w => w.Key, w =>
        {
            var (frequency, amount) = w.Value;
            // Share information with the category until this weekday has several purchases of its own.
            var activeAmount = (amount.Value * amount.Count + categoryAmount.Value * 2) / (amount.Count + 2);
            var datedAmount = frequency.Value >= .45m ? activeAmount * frequency.Value : 0;
            return new SpendingEstimate(Round(datedAmount), frequency.Count);
        });
    }

    private sealed record IncomeEstimate(CalendarTimingRule Rule, int Offset, decimal Amount, int Samples)
    {
        public DateOnly PredictDate(DateOnly due) => Predict(Rule, due, Offset);
    }

    private static IncomeEstimate? LearnIncome(IEnumerable<(DateOnly Due, Transaction Transaction)> observations)
    {
        var amount = new Memory();
        var offset = new Memory();
        var rules = Enum.GetValues<CalendarTimingRule>().Where(r => r != CalendarTimingRule.ConfiguredDate).ToArray();
        var scores = new int[rules.Length];
        var wins = new int[rules.Length];
        foreach (var (due, transaction) in observations)
        {
            var actualOffset = transaction.Date.DayNumber - due.DayNumber;
            for (var i = 0; i < rules.Length; i++)
            {
                // Compare each rule before updating with this arrival; one unusual deposit cannot decide a rule.
                var prediction = Predict(rules[i], due, (int)RoundOffset(offset.Value));
                var baselineError = Math.Min(14, Math.Abs(actualOffset));
                var ruleError = Math.Min(14, Math.Abs(transaction.Date.DayNumber - prediction.DayNumber));
                scores[i] += baselineError - ruleError;
                if (ruleError < baselineError) wins[i]++;
            }
            amount.ObserveAmount(transaction.Amount);
            offset.Observe(Math.Clamp(actualOffset, -14, 14), initial: 0);
        }
        if (amount.Count < MinimumIncomeSamples) return null;
        var rule = Enumerable.Range(0, rules.Length).Where(i => wins[i] >= 2 && scores[i] >= 2)
            .OrderByDescending(i => scores[i]).Select(i => rules[i]).FirstOrDefault();
        return new(rule, (int)RoundOffset(offset.Value), Round(amount.Value), amount.Count);
    }

    private static DateOnly Predict(CalendarTimingRule rule, DateOnly due, int offset) => rule switch
    {
        CalendarTimingRule.PreviousWeekday => Weekday(due, -1),
        CalendarTimingRule.NextWeekday => Weekday(due, 1),
        CalendarTimingRule.LastWeekday => Weekday(new(due.Year, due.Month, DateTime.DaysInMonth(due.Year, due.Month)), -1),
        CalendarTimingRule.UsualOffset => due.AddDays(offset),
        _ => due
    };

    private static DateOnly Weekday(DateOnly date, int direction)
    {
        while (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) date = date.AddDays(direction);
        return date;
    }

    private static decimal Round(decimal amount) => decimal.Round(amount, 2, MidpointRounding.AwayFromZero);
    private static decimal RoundOffset(decimal offset) => decimal.Round(offset, 0, MidpointRounding.AwayFromZero);

    private sealed class Memory
    {
        private decimal _longMean;
        private decimal _recentMean;
        public int Count { get; private set; }
        public decimal Value => .35m * _longMean + .65m * _recentMean;

        public void Observe(decimal value, decimal? initial = null)
        {
            Count++;
            _longMean += (value - _longMean) / Count;
            _recentMean = Count == 1 ? initial ?? value : _recentMean + .25m * (value - _recentMean);
        }

        public void ObserveAmount(decimal value)
        {
            if (Count >= 3) value = Math.Clamp(value, Value / 2, Value * 1.5m);
            Observe(value);
        }
    }
}
