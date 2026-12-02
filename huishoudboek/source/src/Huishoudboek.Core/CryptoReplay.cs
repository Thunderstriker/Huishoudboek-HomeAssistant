namespace Huishoudboek.Core;

public enum CryptoDirection { Bottom, Top }
public enum CryptoStrategy { Reversal, Baseline }
public enum CryptoStage { Setup, Confirmed, Invalidated, Expired, DataGap }
public enum CryptoWindow { Exploration, ForwardTest, Holdout }
public enum CryptoOutcomeState { Complete, AwaitingCandles, MissingData, OutsideWindow }
public enum CryptoEvidenceKind { WeeklyMove, ZoneTest, FailedHigh, DailyBreak, RangeBreak, Momentum, Volume, Volatility, MonthlyMove, RelativeStrength }
public enum CryptoEvidenceSide { Supports, Opposes, Neutral, Unknown }

public sealed record CryptoEvidence(CryptoEvidenceKind Kind, CryptoEvidenceSide Side, decimal? Value = null);
public sealed record CryptoZone(decimal Low, decimal High);
public sealed record CryptoSignal(DateOnly Day, CryptoDirection Direction, CryptoStrategy Strategy, CryptoStage Stage, decimal Close,
    DateOnly SetupDay, DateOnly? Expires, decimal? Trigger, decimal? Invalidation, CryptoZone? Zone, CryptoEvidence[] Evidence);
public sealed record CryptoOutcome(int Days, CryptoOutcomeState State, decimal? DirectionalReturn = null, decimal? AdverseMove = null);
public sealed record CryptoObservation(CryptoSignal Signal, CryptoOutcome[] Outcomes);
public sealed record CryptoReplayRequest(CryptoSeries Series, CryptoWindow Window, DateOnly? From, DateOnly? Through);
public sealed record CryptoRules(int WarmupWeeks, int PivotNeighbors, int MaxZoneWeeks, int TrendLookbackWeeks, decimal TrendMove,
    int RangeDays, int ReboundDays, int VolatilityDays, decimal ZoneRangeFactor, decimal MinZoneWidth, decimal MaxZoneWidth,
    int ExpiryDays, int RearmDays, int MomentumDays, decimal MomentumMove, decimal HighVolumeRatio, decimal HighVolatilityRatio);
public sealed record CryptoReplayResult(DateOnly From, DateOnly Through, int EvaluatedDays, int[] OutcomeDays, CryptoObservation[] Observations);

public static class CryptoReplay
{
    public const int RuleVersion = 1;
    public static CryptoRules Rules { get; } = new(6, 1, 26, 3, .08m, 28, 21, 14, .75m, .01m, .05m, 28, 14, 7, .02m, 1.25m, 2.5m);
    public static IReadOnlyList<int> Horizons { get; } = Array.AsReadOnly(new[] { 14, 28, 56 });

    // Both inputs contain only validated, uniquely dated, closed daily bars, ordered by UTC day.
    // Earlier bars build the same engine state as a full replay but only the selected window emits results.
    public static CryptoReplayResult Run(CryptoReplayRequest request, IReadOnlyList<CryptoCandle> daily, IReadOnlyList<CryptoCandle> btc)
    {
        if (daily.Count == 0 || !Enum.IsDefined(request.Window) || request.From > request.Through ||
            (request.Window != CryptoWindow.Exploration && (request.From == null || request.Through == null)))
            throw new ArgumentException("Invalid replay window or missing candles.", nameof(request));

        var from = request.From ?? daily[0].Day;
        var through = request.Through is { } end && end < daily[^1].Day ? end : daily[^1].Day;
        if (through < from || !daily.Any(c => c.Day >= from && c.Day <= through))
            throw new ArgumentException("No candles in replay window.", nameof(request));

        var weeks = CryptoMarket.Rollup(daily, through, monthly: false);
        var months = CryptoMarket.Rollup(daily, through, monthly: true);
        var btcDays = btc.ToDictionary(c => c.Day);
        var rules = Rules;
        var output = new List<CryptoSignal>();
        var pending = new CryptoSignal?[2];
        var rearm = new DateOnly[2];
        var baselineRearm = new DateOnly[2];
        var week = -1;
        var month = -1;
        var segment = 0;
        var eligible = 0;

        for (var i = 0; i < daily.Count && daily[i].Day <= through; i++)
        {
            var bar = daily[i];
            var gap = i > 0 && daily[i - 1].Day.AddDays(1) != bar.Day;
            if (gap) segment = i;
            while (week + 1 < weeks.Length && weeks[week + 1].Day <= bar.Day) week++;
            while (month + 1 < months.Length && months[month + 1].Day <= bar.Day) month++;
            var latestWeek = CryptoMarket.WeekStart(bar.Day).AddDays(bar.Day.DayOfWeek == DayOfWeek.Sunday ? 6 : -1);
            var weeklyStart = week;
            if (week >= 0)
                while (weeklyStart > 0 && week - weeklyStart + 1 < rules.MaxZoneWeeks &&
                    weeks[weeklyStart - 1].Day.AddDays(7) == weeks[weeklyStart].Day) weeklyStart--;
            var ready = week >= 0 && i - segment >= rules.RangeDays && week - weeklyStart + 1 >= rules.WarmupWeeks && weeks[week].Day == latestWeek;
            if (ready && bar.Day >= from) eligible++;

            foreach (var direction in Enum.GetValues<CryptoDirection>())
            {
                var index = (int)direction;
                var bottom = direction == CryptoDirection.Bottom;
                void Emit(CryptoSignal signal) { if (signal.Day >= from) output.Add(signal); }

                if (pending[index] is { } setup)
                {
                    CryptoStage? stage = gap ? CryptoStage.DataGap : bar.Day > setup.Expires ? CryptoStage.Expired :
                        (bottom ? bar.Close < setup.Invalidation : bar.Close > setup.Invalidation) ? CryptoStage.Invalidated :
                        (bottom ? bar.Close > setup.Trigger : bar.Close < setup.Trigger) ? CryptoStage.Confirmed : null;
                    if (stage != null)
                    {
                        var evidence = stage == CryptoStage.Confirmed
                            ? Context(daily, i, segment, months, month, btcDays, request.Series.Pair, direction)
                                .Prepend(new CryptoEvidence(CryptoEvidenceKind.DailyBreak, CryptoEvidenceSide.Supports, setup.Trigger)).ToArray()
                            : [];
                        Emit(setup with { Day = bar.Day, Stage = stage.Value, Close = bar.Close, Evidence = evidence });
                        pending[index] = null;
                        rearm[index] = bar.Day.AddDays(rules.RearmDays);
                    }
                }

                if (!ready) continue;
                if (bar.Day >= baselineRearm[index])
                {
                    // Same warm-up and calendar as the candidate; no trend, zone or momentum filter.
                    var range = Enumerable.Range(i - rules.RangeDays, rules.RangeDays);
                    var level = bottom ? range.Max(p => daily[p].High) : range.Min(p => daily[p].Low);
                    if (bottom ? bar.Close > level : bar.Close < level)
                    {
                        Emit(new(bar.Day, direction, CryptoStrategy.Baseline, CryptoStage.Confirmed, bar.Close, bar.Day, null, level, null, null,
                            [new(CryptoEvidenceKind.RangeBreak, CryptoEvidenceSide.Supports, level)]));
                        baselineRearm[index] = bar.Day.AddDays(rules.RearmDays);
                    }
                }

                if (pending[index] != null || bar.Day < rearm[index]) continue;
                var trend = Change(weeks[week - rules.TrendLookbackWeeks].Close, weeks[week].Close);
                if (bottom ? trend > -rules.TrendMove : trend < rules.TrendMove) continue;

                var halfWidth = Math.Clamp(AverageRange(daily, i) * rules.ZoneRangeFactor,
                    bar.Close * rules.MinZoneWidth, bar.Close * rules.MaxZoneWidth);
                var levels = Pivots(weeks, weeklyStart, week, lows: bottom);
                var zone = Zones(levels, halfWidth)
                    .Where(z => bottom ? bar.Low <= z.High && bar.High >= z.Low && bar.Close >= z.Low
                        : bar.High >= z.Low && bar.Close < Math.Min(z.High, bar.High) && bar.Close < bar.Open)
                    .OrderBy(z => Math.Abs(bar.Close - (z.High + z.Low) / 2)).FirstOrDefault();
                if (zone == null) continue;

                var pivot = Pivots(daily, Math.Max(segment, i - rules.ReboundDays), i - 1, lows: !bottom)
                    .LastOrDefault(p => bottom ? p > bar.Close + halfWidth / 2 : p < bar.Close - halfWidth / 2);
                var invalidation = bottom ? Math.Max(0, Math.Min(bar.Low, zone.Low) - halfWidth) : Math.Max(bar.High, zone.High) + halfWidth;
                var setupEvidence = Context(daily, i, segment, months, month, btcDays, request.Series.Pair, direction)
                    .Prepend(new CryptoEvidence(bottom ? CryptoEvidenceKind.ZoneTest : CryptoEvidenceKind.FailedHigh, CryptoEvidenceSide.Supports))
                    .Prepend(new CryptoEvidence(CryptoEvidenceKind.WeeklyMove, CryptoEvidenceSide.Supports, trend)).ToArray();
                var opened = new CryptoSignal(bar.Day, direction, CryptoStrategy.Reversal, CryptoStage.Setup, bar.Close, bar.Day,
                    bar.Day.AddDays(rules.ExpiryDays), pivot == 0 ? null : pivot, invalidation, zone, setupEvidence);
                pending[index] = opened;
                Emit(opened);
            }
        }

        var byDay = daily.ToDictionary(c => c.Day);
        return new(from, through, eligible, Horizons.ToArray(), output.Select(s => new CryptoObservation(s, s.Stage == CryptoStage.Confirmed
            ? Horizons.Select(days => Measure(s, days, request.Through, daily[^1].Day, byDay)).ToArray() : [])).ToArray());
    }

    private static IEnumerable<decimal> Pivots(IReadOnlyList<CryptoCandle> bars, int first, int knownThrough, bool lows)
        => ConfirmedPivots(bars, first, knownThrough, lows).Select(bar => lows ? bar.Low : bar.High);

    internal static IEnumerable<CryptoCandle> ConfirmedPivots(IReadOnlyList<CryptoCandle> bars, int first, int knownThrough, bool lows)
    {
        var n = Rules.PivotNeighbors;
        decimal Price(int i) => lows ? bars[i].Low : bars[i].High;
        for (var i = first + n; i <= knownThrough - n; i++)
        {
            var center = Price(i);
            if (Enumerable.Range(i - n, 2 * n + 1).All(j => j == i || (lows ? Price(j) > center : Price(j) < center)))
                yield return bars[i];
        }
    }

    internal static IEnumerable<CryptoZone> Zones(IEnumerable<decimal> levels, decimal halfWidth)
    {
        // Anchor each group at its lowest pivot to keep chains of pivots from making one giant zone.
        decimal? first = null;
        decimal last = 0;
        foreach (var level in levels.Order())
        {
            if (first != null && level - first > halfWidth)
            {
                yield return new(Math.Max(0, first.Value - halfWidth), last + halfWidth);
                first = null;
            }
            first ??= level;
            last = level;
        }
        if (first != null) yield return new(Math.Max(0, first.Value - halfWidth), last + halfWidth);
    }

    internal static decimal AverageRange(IReadOnlyList<CryptoCandle> daily, int i) =>
        Enumerable.Range(i - Rules.VolatilityDays, Rules.VolatilityDays).Average(p => daily[p].High - daily[p].Low);

    private static IEnumerable<CryptoEvidence> Context(IReadOnlyList<CryptoCandle> bars, int i, int segment,
        IReadOnlyList<CryptoCandle> months, int month, IReadOnlyDictionary<DateOnly, CryptoCandle> btc, CryptoPair pair, CryptoDirection direction)
    {
        var bar = bars[i];
        var sign = direction == CryptoDirection.Bottom ? 1 : -1;
        CryptoEvidence Directional(CryptoEvidenceKind kind, decimal? value) => new(kind, value == null ? CryptoEvidenceSide.Unknown :
            value * sign >= Rules.MomentumMove ? CryptoEvidenceSide.Supports : value * sign <= -Rules.MomentumMove ? CryptoEvidenceSide.Opposes : CryptoEvidenceSide.Neutral, value);

        var previous = i - Rules.MomentumDays;
        yield return Directional(CryptoEvidenceKind.Momentum, previous >= segment ? Change(bars[previous].Close, bar.Close) : null);
        var expectedMonth = bar.Day == CryptoMarket.MonthStart(bar.Day).AddMonths(1).AddDays(-1)
            ? bar.Day : CryptoMarket.MonthStart(bar.Day).AddDays(-1);
        yield return Directional(CryptoEvidenceKind.MonthlyMove, month > 0 && months[month].Day == expectedMonth &&
            months[month - 1].Day == CryptoMarket.MonthStart(months[month].Day).AddDays(-1) ? Change(months[month - 1].Close, months[month].Close) : null);

        var lookback = Enumerable.Range(Math.Max(segment, i - Rules.VolatilityDays), Math.Min(i - segment, Rules.VolatilityDays));
        var volumes = lookback.Select(p => bars[p].Volume).ToArray();
        var averageVolume = volumes.Length == Rules.VolatilityDays && volumes.All(v => v.HasValue) ? volumes.Average() : null;
        var volumeRatio = averageVolume > 0 ? bar.Volume / averageVolume : null;
        var signedBody = (bar.Close - bar.Open) * sign;
        yield return new(CryptoEvidenceKind.Volume, volumeRatio == null ? CryptoEvidenceSide.Unknown :
            volumeRatio < Rules.HighVolumeRatio || signedBody == 0 ? CryptoEvidenceSide.Neutral :
            signedBody > 0 ? CryptoEvidenceSide.Supports : CryptoEvidenceSide.Opposes, volumeRatio);

        var averageRange = i - segment >= Rules.VolatilityDays ? AverageRange(bars, i) : 0;
        var rangeRatio = averageRange > 0 ? (bar.High - bar.Low) / averageRange : (decimal?)null;
        yield return new(CryptoEvidenceKind.Volatility, rangeRatio == null ? CryptoEvidenceSide.Unknown :
            rangeRatio >= Rules.HighVolatilityRatio ? CryptoEvidenceSide.Opposes : CryptoEvidenceSide.Neutral, rangeRatio);

        if (pair == CryptoPair.EthUsd)
            yield return Directional(CryptoEvidenceKind.RelativeStrength, previous >= segment &&
                Enumerable.Range(previous, Rules.MomentumDays + 1).All(p => btc.ContainsKey(bars[p].Day))
                ? Change(bars[previous].Close, bar.Close) - Change(btc[bars[previous].Day].Close, btc[bar.Day].Close) : null);
    }

    private static decimal Change(decimal from, decimal to) => to / from - 1;

    private static CryptoOutcome Measure(CryptoSignal signal, int days, DateOnly? boundary, DateOnly dataThrough,
        IReadOnlyDictionary<DateOnly, CryptoCandle> candles)
    {
        var end = signal.Day.AddDays(days);
        if (end > boundary) return new(days, CryptoOutcomeState.OutsideWindow);
        var worst = 0m;
        var bottom = signal.Direction == CryptoDirection.Bottom;
        for (var day = signal.Day.AddDays(1); day <= end; day = day.AddDays(1))
        {
            if (day > dataThrough) return new(days, CryptoOutcomeState.AwaitingCandles);
            if (!candles.TryGetValue(day, out var bar)) return new(days, CryptoOutcomeState.MissingData);
            worst = Math.Max(worst, bottom ? -Change(signal.Close, bar.Low) : Change(signal.Close, bar.High));
        }
        return new(days, CryptoOutcomeState.Complete, Change(signal.Close, candles[end].Close) * (bottom ? 1 : -1), worst);
    }
}
