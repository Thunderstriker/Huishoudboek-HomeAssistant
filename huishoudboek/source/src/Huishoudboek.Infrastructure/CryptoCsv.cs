using System.Globalization;
using System.Text;
using Huishoudboek.Core;

namespace Huishoudboek.Infrastructure;

public enum CryptoImportIssueKind { Invalid, Unfinished, Duplicate, FileConflict, StoredConflict }
public sealed record CryptoImportIssue(int Line, DateOnly? Day, CryptoImportIssueKind Kind);
public sealed record CryptoCsvRow(int Line, CryptoCandle Candle);
public sealed record CryptoCsvFile(CryptoCsvRow[] Rows, CryptoImportIssue[] Issues);
public sealed record CryptoImportReview(CryptoSeries Series, int NewCount, CryptoImportIssue[] Issues, CryptoCoverage Coverage);

public static class CryptoCsv
{
    public const int MaximumBytes = 2 * 1024 * 1024;
    public const int MaximumLines = 25_000;
    public const string Header = "date,open,high,low,close,volume";

    public static async Task<CryptoCsvFile> ReadAsync(Stream source, DateOnly utcToday, CancellationToken token = default)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int size;
        while ((size = await source.ReadAsync(chunk, token)) > 0)
        {
            if (buffer.Length + size > MaximumBytes) throw new InvalidDataException("Invalid CSV size.");
            buffer.Write(chunk, 0, size);
        }
        buffer.Position = 0;
        using var reader = new StreamReader(buffer, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
        if (!string.Equals(reader.ReadLine()?.TrimStart('\ufeff').Trim(), Header, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid CSV header.");

        var rows = new Dictionary<DateOnly, CryptoCsvRow>();
        var conflicts = new HashSet<DateOnly>();
        var issues = new List<CryptoImportIssue>();
        for (var line = 2; reader.ReadLine() is { } text; line++)
        {
            token.ThrowIfCancellationRequested();
            if (line > MaximumLines) throw new InvalidDataException("Invalid CSV size.");
            if (string.IsNullOrWhiteSpace(text)) continue;
            var cells = text.Split(',', count: 7, StringSplitOptions.TrimEntries);
            if (cells.Length != 6 || !DateOnly.TryParseExact(cells[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) || day < CryptoMarket.Earliest)
            { issues.Add(new(line, null, CryptoImportIssueKind.Invalid)); continue; }
            if (day >= utcToday) { issues.Add(new(line, day, CryptoImportIssueKind.Unfinished)); continue; }
            decimal? volume = null;
            if (cells[5].Length > 0)
            {
                if (!Number(cells[5], out var value)) { issues.Add(new(line, day, CryptoImportIssueKind.Invalid)); continue; }
                volume = value;
            }
            if (!Number(cells[1], out var open) || !Number(cells[2], out var high) || !Number(cells[3], out var low) || !Number(cells[4], out var close) ||
                !CryptoMarket.Valid(new(day, open, high, low, close, volume)))
            { issues.Add(new(line, day, CryptoImportIssueKind.Invalid)); continue; }

            var candle = new CryptoCandle(day, open, high, low, close, volume);
            if (conflicts.Contains(day)) issues.Add(new(line, day, CryptoImportIssueKind.FileConflict));
            else if (!rows.TryGetValue(day, out var first)) rows.Add(day, new(line, candle));
            else if (first.Candle == candle) issues.Add(new(line, day, CryptoImportIssueKind.Duplicate));
            else
            {
                issues.Add(new(first.Line, day, CryptoImportIssueKind.FileConflict));
                issues.Add(new(line, day, CryptoImportIssueKind.FileConflict));
                conflicts.Add(day);
                rows.Remove(day);
            }
        }
        // A date with inconsistent rows is excluded in full, including copies of the initial row.
        return new(rows.Values.OrderBy(r => r.Candle.Day).ToArray(), issues.Select(i => i.Kind == CryptoImportIssueKind.Duplicate &&
            i.Day is { } d && conflicts.Contains(d) ? i with { Kind = CryptoImportIssueKind.FileConflict } : i).OrderBy(i => i.Line).ToArray());
    }

    private static bool Number(string raw, out decimal amount)
    {
        amount = 0;
        var point = raw.IndexOf('.');
        return (point < 0 || raw.Length - point - 1 <= 8) &&
            decimal.TryParse(raw, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out amount);
    }
}
