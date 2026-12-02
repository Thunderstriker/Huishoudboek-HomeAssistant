namespace Huishoudboek.Core;

public enum CryptoTrendDirection { Unclear, Rising, Falling }
public enum CryptoOutlookStatus { InsufficientHistory, MixedTrend, NoZone, AlreadyInZone, BeyondHorizon, ReachesZone }

public sealed record CryptoChartPoint(DateOnly Day, decimal Price);
public sealed record CryptoTrendLine(CryptoChartPoint From, CryptoChartPoint To);
public sealed record CryptoScenario(CryptoChartPoint Target, int Week);
public sealed record CryptoTrendSnapshot(CryptoCandle[] Bars, CryptoTrendDirection Direction, decimal? WeeklyPace,
    CryptoTrendLine? SwingHighs, CryptoTrendLine? SwingLows, CryptoZone? Support, CryptoZone? Resistance,
    CryptoChartPoint? BreakAbove, CryptoChartPoint? BreakBelow, CryptoOutlookStatus Status, CryptoScenario? Scenario);

// Current market context, not part of the replay rules or stored signal history.
public static class CryptoTrend
{
    public const int HorizonDays = 56;
    public static int HistoryDays => CryptoReplay.Rules.MaxZoneWeeks * 7 + 6;

    // Input is ordered, unique, closed daily candles from a single series.
    public static CryptoTrendSnapshot? Describe(IReadOnlyList<CryptoCandle> history)
    {
        if (history.Count == 0) return null;
        var last = history[^1];
        var bars = history.Reverse().TakeWhile(b => last.Day.DayNumber - b.Day.DayNumber < HistoryDays).Reverse().ToArray();
        var first = bars.Length - 1;
        while (first > 0 && bars[first].Day.DayNumber - bars[first - 1].Day.DayNumber == 1) first--;
        var contiguous = bars[first..];
        var weeks = CryptoMarket.Rollup(contiguous, last.Day, monthly: false).TakeLast(CryptoReplay.Rules.MaxZoneWeeks).ToArray();
        var rules = CryptoReplay.Rules;
        if (weeks.Length < rules.WarmupWeeks)
            return new(bars, CryptoTrendDirection.Unclear, null, null, null, null, null, null, null, CryptoOutlookStatus.InsufficientHistory, null);

        CryptoChartPoint[] WeeklyPivots(bool lows) => CryptoReplay.ConfirmedPivots(weeks, 0, weeks.Length - 1, lows)
            .Select(b => new CryptoChartPoint(b.Day, lows ? b.Low : b.High)).ToArray();
        static CryptoTrendLine? Line(CryptoChartPoint[] points) => points.Length < 2 ? null : new(points[^2], points[^1]);
        var highs = WeeklyPivots(lows: false);
        var lows = WeeklyPivots(lows: true);
        var highLine = Line(highs);
        var lowLine = Line(lows);
        var earlierClose = weeks[^(rules.TrendLookbackWeeks + 1)].Close;
        var closeChange = weeks[^1].Close - earlierClose;
        var move = weeks[^1].Close / earlierClose - 1;

        var direction = highLine is null || lowLine is null ? CryptoTrendDirection.Unclear :
            highLine.To.Price > highLine.From.Price && lowLine.To.Price > lowLine.From.Price && move >= rules.TrendMove ? CryptoTrendDirection.Rising :
            highLine.To.Price < highLine.From.Price && lowLine.To.Price < lowLine.From.Price && move <= -rules.TrendMove ? CryptoTrendDirection.Falling :
            CryptoTrendDirection.Unclear;
        // A daily close through the opposite weekly swing supersedes that older structure.
        if ((direction == CryptoTrendDirection.Falling && last.Close > highLine!.To.Price) ||
            (direction == CryptoTrendDirection.Rising && last.Close < lowLine!.To.Price)) direction = CryptoTrendDirection.Unclear;

        var width = Math.Clamp(CryptoReplay.AverageRange(contiguous, contiguous.Length - 1) * rules.ZoneRangeFactor,
            last.Close * rules.MinZoneWidth, last.Close * rules.MaxZoneWidth);
        var support = CryptoReplay.Zones(lows.Select(p => p.Price), width).LastOrDefault(z => z.Low <= last.Close);
        var resistance = CryptoReplay.Zones(highs.Select(p => p.Price), width).FirstOrDefault(z => z.High >= last.Close);
        CryptoChartPoint? RecentBreak(bool below) => CryptoReplay.ConfirmedPivots(contiguous,
                Math.Max(0, contiguous.Length - 1 - rules.ReboundDays), contiguous.Length - 1, lows: below)
            .Select(b => new CryptoChartPoint(b.Day, below ? b.Low : b.High))
            .LastOrDefault(p => below ? p.Price < last.Close : p.Price > last.Close);

        var pace = closeChange / rules.TrendLookbackWeeks;
        var (status, scenario) = Outlook(last, direction, closeChange, rules.TrendLookbackWeeks, support, resistance);
        return new(bars, direction, pace, highLine, lowLine, support, resistance, RecentBreak(false), RecentBreak(true), status, scenario);
    }

    private static (CryptoOutlookStatus, CryptoScenario?) Outlook(CryptoCandle last, CryptoTrendDirection direction,
        decimal closeChange, int lookbackWeeks, CryptoZone? support, CryptoZone? resistance)
    {
        if (direction == CryptoTrendDirection.Unclear) return (CryptoOutlookStatus.MixedTrend, null);
        var rising = direction == CryptoTrendDirection.Rising;
        var zone = rising ? resistance : support;
        if (zone is null) return (CryptoOutlookStatus.NoZone, null);
        var edge = rising ? zone.Low : zone.High;
        if (rising ? last.Close >= edge : last.Close <= edge) return (CryptoOutlookStatus.AlreadyInZone, null);
        var days = (edge - last.Close) * (lookbackWeeks * 7) / closeChange;
        if (days > HorizonDays) return (CryptoOutlookStatus.BeyondHorizon, null);
        return (CryptoOutlookStatus.ReachesZone, new(new(last.Day.AddDays((int)Math.Ceiling(days)), edge), (int)Math.Ceiling(days / 7)));
    }
}
