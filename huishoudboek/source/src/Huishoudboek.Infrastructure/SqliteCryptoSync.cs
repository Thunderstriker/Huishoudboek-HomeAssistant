using System.Globalization;
using Huishoudboek.Core;
using Microsoft.Data.Sqlite;

namespace Huishoudboek.Infrastructure;

public enum CryptoSyncStatus { Pending, Current, Incomplete, OutsideKrakenHistory, RateLimited, Unavailable, InvalidResponse }

public sealed record CryptoSyncReport(CryptoSeries Series, CryptoSyncStatus Status, DateOnly? Target, DateOnly? Latest,
    DateTimeOffset? LastAttempt, DateTimeOffset? LastSuccess, DateTimeOffset? NextAttempt, int MissingDays, int BeyondWindowDays);
public sealed record CryptoSyncSettings(bool MonitorEnabled, bool AutomaticEnabled, CryptoSyncReport[] Reports);

public sealed record CryptoSyncPlan(CryptoSeries Series, DateOnly From, DateOnly Through, DateOnly FetchFrom, DateOnly[] Missing, DateTimeOffset? LastSuccess);

public sealed partial class SqliteHouseholdStore
{
    private const string CryptoSyncColumns = "source,pair,first_day,target_day,status,attempt_utc,success_utc,next_utc,missing_days,beyond_window";

    private static void CreateCryptoSyncTables(SqliteConnection c, SqliteTransaction tx) => Execute(c, tx, """
        CREATE TABLE crypto_sync_settings(id INTEGER PRIMARY KEY CHECK(id=1), enabled INTEGER NOT NULL CHECK(enabled IN (0,1)));
        INSERT INTO crypto_sync_settings VALUES(1,0);
        CREATE TABLE crypto_sync_state(source TEXT NOT NULL CHECK(source IN ('bitstamp:api','kraken:api')), pair INTEGER NOT NULL CHECK(pair IN (0,1)),
          first_day TEXT NOT NULL, target_day TEXT NOT NULL, status INTEGER NOT NULL, attempt_utc TEXT NOT NULL, success_utc TEXT,
          next_utc TEXT, missing_days INTEGER NOT NULL CHECK(missing_days>=0), beyond_window INTEGER NOT NULL CHECK(beyond_window BETWEEN 0 AND missing_days),
          PRIMARY KEY(source,pair));
        """);

    private static bool CryptoSyncEnabled(SqliteConnection c, SqliteTransaction? tx)
    {
        using var command = CryptoCommand(c, tx, "SELECT enabled FROM crypto_sync_settings WHERE id=1");
        return command.ExecuteScalar() is long value && value is 0 or 1 ? value != 0 : throw new InvalidDataException("Ongeldige instellingen voor automatische crypto-import.");
    }

    private static void WriteCryptoSyncEnabled(SqliteConnection c, SqliteTransaction tx, bool enabled)
    {
        using var command = CryptoCommand(c, tx, "UPDATE crypto_sync_settings SET enabled=$enabled WHERE id=1", ("$enabled", enabled));
        command.ExecuteNonQuery();
    }

    public void SetCryptoSyncEnabled(bool enabled)
    {
        using var c = Open(_path);
        using var tx = c.BeginTransaction();
        if (enabled) RequireCrypto(c, tx);
        WriteCryptoSyncEnabled(c, tx, enabled);
        tx.Commit();
    }

    private static string? SyncTimeText(DateTimeOffset? time) => time?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset? SyncTime(SqliteDataReader row, int i) => row.IsDBNull(i) ? null : DateTimeOffset.ParseExact(row.GetString(i), "O", CultureInfo.InvariantCulture);
    private sealed record SyncRecord(DateOnly From, CryptoSyncReport Report);

    private static Dictionary<CryptoSeries, SyncRecord> ReadCryptoSyncRows(SqliteConnection c, SqliteTransaction? tx)
    {
        using var command = CryptoCommand(c, tx, $"SELECT {CryptoSyncColumns} FROM crypto_sync_state");
        using var reader = command.ExecuteReader();
        var rows = new Dictionary<CryptoSeries, SyncRecord>();
        while (reader.Read())
        {
            var series = new CryptoSeries(reader.GetString(0), (CryptoPair)reader.GetInt32(1));
            rows.Add(series, new(CryptoDate(reader.GetString(2)), new(series, (CryptoSyncStatus)reader.GetInt32(4), CryptoDate(reader.GetString(3)),
                null, SyncTime(reader, 5), SyncTime(reader, 6), SyncTime(reader, 7), reader.GetInt32(8), reader.GetInt32(9))));
        }
        return rows;
    }

    public CryptoSyncSettings ReadCryptoSyncSettings()
    {
        using var c = Open(_path, true);
        using var tx = c.BeginTransaction(deferred: true);
        var enabled = CryptoState(c, tx).Enabled;
        var automatic = CryptoSyncEnabled(c, tx);
        var rows = ReadCryptoSyncRows(c, tx);
        var reports = new List<CryptoSyncReport>();
        foreach (var series in CryptoFeeds.Series)
        {
            using var latest = CryptoCommand(c, tx, "SELECT MAX(day) FROM crypto_candles WHERE source=$source AND pair=$pair", ("$source", series.Source), ("$pair", (int)series.Pair));
            var report = rows.TryGetValue(series, out var saved) ? saved.Report : new(series, CryptoSyncStatus.Pending, null, null, null, null, null, 0, 0);
            reports.Add(report with { Latest = latest.ExecuteScalar() is string day ? CryptoDate(day) : null });
        }
        return new(enabled, enabled && automatic, reports.ToArray());
    }

    public CryptoSyncPlan? PlanCryptoSync(CryptoSeries series, DateTimeOffset now, DateOnly lastClosed)
    {
        if (!CryptoFeeds.Series.Contains(series)) throw new ArgumentException("Unknown automatic crypto feed.", nameof(series));
        using var c = Open(_path, true);
        using var tx = c.BeginTransaction(deferred: true);
        if (!CryptoState(c, tx).Enabled || !CryptoSyncEnabled(c, tx)) return null;
        var rows = ReadCryptoSyncRows(c, tx);
        rows.TryGetValue(series, out var previous);
        if (previous?.Report.NextAttempt > now || rows.Any(row => row.Key.Source == series.Source &&
            row.Value.Report.Status == CryptoSyncStatus.RateLimited && row.Value.Report.NextAttempt > now)) return null;

        var bitstamp = series.Source == CryptoFeeds.Bitstamp;
        if (bitstamp && previous?.Report.Status == CryptoSyncStatus.Current) return null;
        var krakenFloor = DateOnly.FromDateTime(now.UtcDateTime).AddDays(-CryptoFeeds.KrakenClosedDays);
        var from = previous?.From ?? (bitstamp ? CryptoFeeds.BitstampFirstDay(series.Pair) : krakenFloor);
        var through = bitstamp ? previous?.Report.Target ?? lastClosed : lastClosed;
        if (through < from || (!bitstamp && through < previous?.Report.Target)) return null;

        using var stored = CryptoCommand(c, tx, "SELECT day FROM crypto_candles WHERE source=$source AND pair=$pair AND day BETWEEN $from AND $through",
            ("$source", series.Source), ("$pair", (int)series.Pair), ("$from", Iso(from)), ("$through", Iso(through)));
        using var reader = stored.ExecuteReader();
        var days = new HashSet<DateOnly>();
        while (reader.Read()) days.Add(CryptoDate(reader.GetString(0)));
        var missing = Enumerable.Range(from.DayNumber, through.DayNumber - from.DayNumber + 1).Select(DateOnly.FromDayNumber).Where(d => !days.Contains(d)).ToArray();
        return new(series, from, through, bitstamp || from > krakenFloor ? from : krakenFloor, missing, previous?.Report.LastSuccess);
    }

    public int CompleteCryptoSync(CryptoSyncPlan plan, IReadOnlyList<CryptoCandle> bars, DateTimeOffset now, DateTimeOffset nextDaily,
        CryptoSyncStatus? failure, DateTimeOffset? retryAfter = null)
    {
        using var c = Open(_path);
        using var tx = c.BeginTransaction();
        var revision = RequireCrypto(c, tx);
        if (!CryptoSyncEnabled(c, tx)) throw new InvalidOperationException("Automatische crypto-import staat uit.");

        var missing = plan.Missing.ToHashSet();
        if (bars.Any(b => b.Day < plan.FetchFrom || b.Day > plan.Through || !CryptoMarket.Valid(b) || !missing.Remove(b.Day)))
            throw new InvalidDataException("Ongeldige dagkoers voor automatische crypto-import.");
        AppendCryptoCandles(c, tx, plan.Series, revision, bars);

        var beyond = missing.Count(day => day < plan.FetchFrom);
        var status = failure ?? (missing.Count > beyond ? CryptoSyncStatus.Incomplete : beyond != 0 ? CryptoSyncStatus.OutsideKrakenHistory : CryptoSyncStatus.Current);
        var success = status is CryptoSyncStatus.Current or CryptoSyncStatus.OutsideKrakenHistory;
        DateTimeOffset? next = success ? plan.Series.Source == CryptoFeeds.Kraken ? nextDaily : null : now.AddHours(1);
        if (!success && retryAfter > next) next = retryAfter;
        using var save = CryptoCommand(c, tx, $"INSERT OR REPLACE INTO crypto_sync_state ({CryptoSyncColumns}) VALUES($source,$pair,$from,$target,$status,$attempt,$success,$next,$missing,$beyond)",
            ("$source", plan.Series.Source), ("$pair", (int)plan.Series.Pair), ("$from", Iso(plan.From)), ("$target", Iso(plan.Through)),
            ("$status", (int)status), ("$attempt", SyncTimeText(now)), ("$success", SyncTimeText(success && (bars.Count > 0 || plan.LastSuccess == null) ? now : plan.LastSuccess)),
            ("$next", SyncTimeText(next)), ("$missing", missing.Count), ("$beyond", beyond));
        save.ExecuteNonQuery();
        tx.Commit();
        return bars.Count;
    }

    private static void ValidateCryptoSyncBackup(SqliteConnection c)
    {
        var enabled = CryptoSyncEnabled(c, null);
        if (enabled && !CryptoState(c).Enabled) throw new InvalidDataException("Ongeldige instellingen voor automatische crypto-import.");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        foreach (var (series, row) in ReadCryptoSyncRows(c, null))
            if (!CryptoFeeds.Series.Contains(series) || row.From < CryptoMarket.Earliest || row.Report.Target < row.From || row.Report.Target >= today ||
                row.Report.LastAttempt == null || !Enum.IsDefined(row.Report.Status) || row.Report.Status == CryptoSyncStatus.Pending ||
                row.Report.MissingDays < row.Report.BeyondWindowDays || row.Report.BeyondWindowDays < 0)
                throw new InvalidDataException("Ongeldige automatische crypto-importhistorie in de back-up.");
    }

    private static void RestoreCryptoSync(SqliteConnection c, SqliteTransaction tx, SqliteConnection source, int version)
    {
        // A database backup is not consent for outbound requests on the installation that restores it.
        WriteCryptoSyncEnabled(c, tx, false);
        Execute(c, tx, "DELETE FROM crypto_sync_state;");
        if (version >= 26) CopyCryptoTable(c, tx, source, "crypto_sync_state", CryptoSyncColumns);
    }
}
