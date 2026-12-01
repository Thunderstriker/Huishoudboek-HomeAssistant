using System.Globalization;
using System.Net;
using System.Text.Json;
using Huishoudboek.Core;
using Huishoudboek.Infrastructure;

namespace Huishoudboek.Service;

internal sealed class CryptoFeedException(CryptoSyncStatus status, DateTimeOffset? retryAfter = null) : Exception
{
    public CryptoSyncStatus Status { get; } = status;
    public DateTimeOffset? RetryAfter { get; } = retryAfter;
}

public sealed class CryptoFeedClient : IDisposable
{
    private readonly HttpClient _http;
    public CryptoFeedClient(HttpClient http)
    {
        _http = http;
        _http.Timeout = TimeSpan.FromSeconds(20);
        _http.MaxResponseContentBufferSize = 1024 * 1024;
    }

    public Task<CryptoCandle[]> BitstampAsync(CryptoPair pair, DateOnly first, DateOnly last, DateTimeOffset now, CancellationToken token)
    {
        var days = last.DayNumber - first.DayNumber + 1;
        if (days is < 1 or > CryptoFeeds.BitstampPageSize) throw new ArgumentOutOfRangeException(nameof(last));
        var path = pair == CryptoPair.BtcUsd ? "btcusd" : "ethusd";
        var url = FormattableString.Invariant($"https://www.bitstamp.net/api/v2/ohlc/{path}/?step=86400&limit={days}&end={Unix(last)}&exclude_current_candle=true");
        return ReadAsync(url, now, json =>
        {
            var data = json.GetProperty("data");
            if (data.GetProperty("pair").GetString() != (pair == CryptoPair.BtcUsd ? "BTC/USD" : "ETH/USD")) throw InvalidResponse();
            return Parse(data.GetProperty("ohlc"), first, last, days, row => Day(row.GetProperty("timestamp")),
                (day, row) => new(day, Number(row.GetProperty("open")), Number(row.GetProperty("high")), Number(row.GetProperty("low")),
                    Number(row.GetProperty("close")), Number(row.GetProperty("volume"))));
        }, token);
    }

    public Task<CryptoCandle[]> KrakenAsync(CryptoPair pair, DateOnly first, DateOnly last, DateTimeOffset now, CancellationToken token)
    {
        var path = pair == CryptoPair.BtcUsd ? "XBTUSD" : "ETHUSD";
        var responseKey = pair == CryptoPair.BtcUsd ? "XXBTZUSD" : "XETHZUSD";
        var url = FormattableString.Invariant($"https://api.kraken.com/0/public/OHLC?pair={path}&interval=1440&since={Unix(first) - 1}");
        return ReadAsync(url, now, json =>
        {
            var errors = json.GetProperty("error").EnumerateArray().Select(e => e.GetString()).ToArray();
            if (errors.Length != 0)
            {
                foreach (var error in errors)
                {
                    const string throttle = "EService:Throttled:";
                    if (error?.Contains("Rate limit exceeded", StringComparison.OrdinalIgnoreCase) == true)
                        throw new CryptoFeedException(CryptoSyncStatus.RateLimited);
                    if (error?.StartsWith(throttle, StringComparison.Ordinal) == true)
                    {
                        var retry = long.TryParse(error[throttle.Length..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) &&
                            seconds is > 0 and <= 253402300799L ? DateTimeOffset.FromUnixTimeSeconds(seconds) : (DateTimeOffset?)null;
                        throw new CryptoFeedException(CryptoSyncStatus.RateLimited, retry);
                    }
                }
                throw new CryptoFeedException(CryptoSyncStatus.Unavailable);
            }
            return Parse(json.GetProperty("result").GetProperty(responseKey), first, last, CryptoFeeds.KrakenClosedDays + 1, row => Day(row[0]),
                (day, row) => row.GetArrayLength() == 8 ? new(day, Number(row[1]), Number(row[2]), Number(row[3]), Number(row[4]), Number(row[6])) : throw InvalidResponse());
        }, token);
    }

    private async Task<CryptoCandle[]> ReadAsync(string url, DateTimeOffset now, Func<JsonElement, CryptoCandle[]> parse, CancellationToken token)
    {
        try
        {
            using var response = await _http.GetAsync(url, token);
            var retry = response.Headers.RetryAfter;
            var retryAt = retry?.Date ?? (retry?.Delta is { } delta && delta <= DateTimeOffset.MaxValue - now ? now.Add(delta) : null);
            if (response.StatusCode == HttpStatusCode.TooManyRequests || !response.IsSuccessStatusCode && retryAt != null)
                throw new CryptoFeedException(CryptoSyncStatus.RateLimited, retryAt);
            if (!response.IsSuccessStatusCode) throw new CryptoFeedException(CryptoSyncStatus.Unavailable);
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            return parse(doc.RootElement);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new CryptoFeedException(CryptoSyncStatus.Unavailable); }
        catch (Exception ex) when (ex is HttpRequestException or IOException) { throw new CryptoFeedException(CryptoSyncStatus.Unavailable); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentException or KeyNotFoundException or OverflowException)
        { throw InvalidResponse(); }
    }

    private static CryptoCandle[] Parse(JsonElement rows, DateOnly first, DateOnly last, int max,
        Func<JsonElement, DateOnly> readDay, Func<DateOnly, JsonElement, CryptoCandle> parse)
    {
        if (rows.GetArrayLength() > max) throw InvalidResponse();
        var seen = new HashSet<DateOnly>();
        var candles = new List<CryptoCandle>();
        foreach (var row in rows.EnumerateArray())
        {
            var day = readDay(row);
            if (day < first || day > last) continue; // Providers can return overlap or a running candle. Never store it.
            var candle = parse(day, row);
            if (!CryptoMarket.Valid(candle) || !seen.Add(day)) throw InvalidResponse();
            candles.Add(candle);
        }
        return candles.OrderBy(b => b.Day).ToArray();
    }

    private static long Unix(DateOnly day) => new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)).ToUnixTimeSeconds();
    private static DateOnly Day(JsonElement value)
    {
        var unix = value.ValueKind == JsonValueKind.String ? long.Parse(value.GetString()!, NumberStyles.None, CultureInfo.InvariantCulture) : value.GetInt64();
        if (unix % 86400 != 0) throw InvalidResponse();
        return DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime);
    }
    private static decimal Number(JsonElement value) => decimal.Parse(value.GetString()!, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
    private static CryptoFeedException InvalidResponse() => new(CryptoSyncStatus.InvalidResponse);
    public void Dispose() => _http.Dispose();
}
