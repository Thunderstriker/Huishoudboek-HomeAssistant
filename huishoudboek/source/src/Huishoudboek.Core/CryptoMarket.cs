namespace Huishoudboek.Core;

public enum CryptoPair { BtcUsd, EthUsd }

public sealed record CryptoSeries(string Source, CryptoPair Pair)
{
    public string Symbol => Pair == CryptoPair.BtcUsd ? "BTC/USD" : "ETH/USD";

    public static bool ValidSource(string? source) => CryptoFeeds.IsAutomaticSource(source) || ValidManualSource(source);

    public static bool ValidManualSource(string? source) => source is { Length: > 0 and <= 60 }
        && char.IsAsciiLetterOrDigit(source[0]) && source.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}

public static class CryptoFeeds
{
    // ':' is not available in a manual source ID, including old imports. The two feeds never share a series.
    public const string Bitstamp = "bitstamp:api";
    public const string Kraken = "kraken:api";
    public const int BitstampPageSize = 1000;
    // Kraken returns up to 720 entries including the still-open day.
    public const int KrakenClosedDays = 719;
    public static IReadOnlyList<CryptoSeries> Series { get; } = Array.AsReadOnly(new CryptoSeries[]
        { new(Bitstamp, CryptoPair.BtcUsd), new(Bitstamp, CryptoPair.EthUsd), new(Kraken, CryptoPair.BtcUsd), new(Kraken, CryptoPair.EthUsd) });
    public static bool IsAutomaticSource(string? source) => source is Bitstamp or Kraken;
    public static DateOnly BitstampFirstDay(CryptoPair pair) => pair == CryptoPair.BtcUsd ? new(2011, 8, 18) : new(2017, 8, 16);
}

// Day is the start of the candle in UTC. The close is known at midnight on Day + 1.
public sealed record CryptoCandle(DateOnly Day, decimal Open, decimal High, decimal Low, decimal Close, decimal? Volume);
public sealed record CryptoGap(DateOnly From, DateOnly Through);
public sealed record CryptoCoverage(int Count, DateOnly? From, DateOnly? Through, CryptoGap[] Gaps)
{
    public static CryptoCoverage Of(IReadOnlyList<CryptoCandle> ordered)
    {
        if (ordered.Count == 0) return new(0, null, null, []);
        var gaps = new List<CryptoGap>();
        for (var i = 1; i < ordered.Count; i++)
            if (ordered[i].Day.DayNumber - ordered[i - 1].Day.DayNumber > 1)
                gaps.Add(new(ordered[i - 1].Day.AddDays(1), ordered[i].Day.AddDays(-1)));
        return new(ordered.Count, ordered[0].Day, ordered[^1].Day, gaps.ToArray());
    }
}

public static class CryptoMarket
{
    public static readonly DateOnly Earliest = new(2009, 1, 3);
    public static bool Valid(CryptoCandle c) => c.Low >= .00000001m && c.High <= 1_000_000_000m && c.Low <= c.High &&
        c.Open >= c.Low && c.Open <= c.High && c.Close >= c.Low && c.Close <= c.High &&
        (c.Volume is null or (>= 0m and <= 1_000_000_000_000_000m)) &&
        decimal.Round(c.Open, 8) == c.Open && decimal.Round(c.High, 8) == c.High &&
        decimal.Round(c.Low, 8) == c.Low && decimal.Round(c.Close, 8) == c.Close &&
        (c.Volume is not { } volume || decimal.Round(volume, 8) == volume);

    public static DateOnly WeekStart(DateOnly day) => day.AddDays(-((int)day.DayOfWeek + 6) % 7);
    public static DateOnly MonthStart(DateOnly day) => new(day.Year, day.Month, 1);

    // Returns only fully covered, closed periods, stamped with the last daily candle date.
    public static CryptoCandle[] Rollup(IEnumerable<CryptoCandle> closed, DateOnly asOf, bool monthly)
    {
        var result = new List<CryptoCandle>();
        foreach (var group in closed.Where(c => c.Day <= asOf).OrderBy(c => c.Day)
                     .GroupBy(c => monthly ? MonthStart(c.Day) : WeekStart(c.Day)))
        {
            var days = monthly ? DateTime.DaysInMonth(group.Key.Year, group.Key.Month) : 7;
            var end = group.Key.AddDays(days - 1);
            var ordered = group.ToArray();
            if (end > asOf || ordered.Length != days || ordered.Where((c, i) => c.Day != group.Key.AddDays(i)).Any()) continue;
            result.Add(new(end, ordered[0].Open, ordered.Max(c => c.High), ordered.Min(c => c.Low), ordered[^1].Close,
                ordered.All(c => c.Volume.HasValue) ? ordered.Sum(c => c.Volume) : null));
        }
        return result.ToArray();
    }
}
