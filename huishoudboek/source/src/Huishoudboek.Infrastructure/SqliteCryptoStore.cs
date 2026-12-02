using System.Globalization;
using System.Text.Json;
using Huishoudboek.Core;
using Microsoft.Data.Sqlite;

namespace Huishoudboek.Infrastructure;

public sealed record CryptoRunInfo(Guid Id, CryptoReplayRequest Request, long DataRevision, int RuleVersion, CryptoRules Rules, DateTimeOffset CreatedUtc);
public sealed record CryptoRun(CryptoRunInfo Info, CryptoReplayResult Replay, CryptoCandle[] Chart);
public sealed record CryptoCatalog(CryptoSeries[] Series, CryptoRunInfo[] Runs);

public sealed partial class SqliteHouseholdStore
{
    private static void CreateCryptoTables(SqliteConnection c, SqliteTransaction tx) => Execute(c, tx, """
        CREATE TABLE crypto_settings(id INTEGER PRIMARY KEY CHECK(id=1), enabled INTEGER NOT NULL CHECK(enabled IN (0,1)), revision INTEGER NOT NULL CHECK(revision>=0));
        INSERT INTO crypto_settings VALUES(1,0,0);
        CREATE TABLE crypto_candles(source TEXT NOT NULL, pair INTEGER NOT NULL CHECK(pair IN (0,1)), day TEXT NOT NULL,
          open TEXT NOT NULL, high TEXT NOT NULL, low TEXT NOT NULL, close TEXT NOT NULL, volume TEXT, revision INTEGER NOT NULL CHECK(revision>0),
          PRIMARY KEY(source,pair,day));
        CREATE TABLE crypto_runs(id TEXT PRIMARY KEY NOT NULL, request TEXT NOT NULL, revision INTEGER NOT NULL CHECK(revision>0), rule INTEGER NOT NULL,
          settings TEXT NOT NULL, created TEXT NOT NULL, result TEXT NOT NULL, UNIQUE(request,revision,rule));
        """);

    private static SqliteCommand CryptoCommand(SqliteConnection c, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = c.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static (bool Enabled, long Revision) CryptoState(SqliteConnection c, SqliteTransaction? tx = null)
    {
        using var command = CryptoCommand(c, tx, "SELECT enabled, revision FROM crypto_settings WHERE id=1");
        using var reader = command.ExecuteReader();
        if (!reader.Read() || reader.GetInt64(0) is < 0 or > 1 || reader.GetInt64(1) < 0)
            throw new InvalidDataException("Ongeldige instellingen voor de cryptomonitor.");
        return (reader.GetBoolean(0), reader.GetInt64(1));
    }

    public bool CryptoEnabled()
    {
        using var c = Open(_path, true);
        return CryptoState(c).Enabled;
    }

    public void SetCryptoEnabled(bool enabled)
    {
        using var c = Open(_path);
        using var tx = c.BeginTransaction();
        using var command = CryptoCommand(c, tx, "UPDATE crypto_settings SET enabled=$enabled WHERE id=1", ("$enabled", enabled));
        command.ExecuteNonQuery();
        if (!enabled) WriteCryptoSyncEnabled(c, tx, false);
        tx.Commit();
    }

    private static long RequireCrypto(SqliteConnection c, SqliteTransaction tx)
    {
        var (enabled, revision) = CryptoState(c, tx);
        if (!enabled) throw new InvalidOperationException("Cryptomonitor is uitgeschakeld.");
        return revision;
    }

    private static decimal CryptoNumber(string value) => decimal.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
    private static string CryptoText(decimal value) => value.ToString("G29", CultureInfo.InvariantCulture);
    private static DateOnly CryptoDate(string value) => DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static CryptoCandle CryptoBar(SqliteDataReader row, int i = 0) => new(CryptoDate(row.GetString(i)), CryptoNumber(row.GetString(i + 1)),
        CryptoNumber(row.GetString(i + 2)), CryptoNumber(row.GetString(i + 3)), CryptoNumber(row.GetString(i + 4)),
        row.IsDBNull(i + 5) ? null : CryptoNumber(row.GetString(i + 5)));

    private static IEnumerable<CryptoCandle> CryptoCandles(SqliteConnection c, SqliteTransaction tx, CryptoSeries series, long revision)
    {
        using var command = CryptoCommand(c, tx, "SELECT day,open,high,low,close,volume FROM crypto_candles WHERE source=$source AND pair=$pair AND revision<=$revision ORDER BY day",
            ("$source", series.Source), ("$pair", (int)series.Pair), ("$revision", revision));
        using var reader = command.ExecuteReader();
        while (reader.Read()) yield return CryptoBar(reader);
    }

    private static (CryptoImportReview Review, List<CryptoCandle> New) ReviewCrypto(SqliteConnection c, SqliteTransaction tx, CryptoSeries series,
        CryptoCsvFile file, long revision)
    {
        if (!CryptoSeries.ValidManualSource(series.Source) || !Enum.IsDefined(series.Pair)) throw new ArgumentException("Invalid manual spot series.", nameof(series));
        var stored = CryptoCandles(c, tx, series, revision).ToDictionary(b => b.Day);
        var pending = new List<CryptoCandle>();
        var issues = file.Issues.ToList();
        foreach (var (line, bar) in file.Rows)
        {
            if (stored.TryGetValue(bar.Day, out var saved))
                issues.Add(new(line, bar.Day, saved == bar ? CryptoImportIssueKind.Duplicate : CryptoImportIssueKind.StoredConflict));
            else pending.Add(bar);
        }
        return (new(series, pending.Count, issues.OrderBy(i => i.Line).ToArray(),
            CryptoCoverage.Of(stored.Values.Concat(pending).OrderBy(b => b.Day).ToArray())), pending);
    }

    public CryptoImportReview ReviewCrypto(CryptoSeries series, CryptoCsvFile file)
    {
        using var c = Open(_path, true);
        using var tx = c.BeginTransaction(deferred: true);
        return ReviewCrypto(c, tx, series, file, RequireCrypto(c, tx)).Review;
    }

    public int ImportCrypto(CryptoSeries series, CryptoCsvFile file)
    {
        using var c = Open(_path);
        using var tx = c.BeginTransaction();
        var revision = RequireCrypto(c, tx);
        var (_, pending) = ReviewCrypto(c, tx, series, file, revision);
        AppendCryptoCandles(c, tx, series, revision, pending);
        tx.Commit();
        return pending.Count;
    }

    private static void AppendCryptoCandles(SqliteConnection c, SqliteTransaction tx, CryptoSeries series, long revision, IReadOnlyList<CryptoCandle> pending)
    {
        if (pending.Count == 0) return;
        using var command = CryptoCommand(c, tx, "INSERT INTO crypto_candles VALUES($source,$pair,$day,$open,$high,$low,$close,$volume,$revision)",
            ("$source", series.Source), ("$pair", (int)series.Pair), ("$revision", checked(revision + 1)));
        foreach (var name in new[] { "$day", "$open", "$high", "$low", "$close", "$volume" }) command.Parameters.AddWithValue(name, DBNull.Value);
        foreach (var bar in pending)
        {
            command.Parameters["$day"].Value = Iso(bar.Day);
            command.Parameters["$open"].Value = CryptoText(bar.Open);
            command.Parameters["$high"].Value = CryptoText(bar.High);
            command.Parameters["$low"].Value = CryptoText(bar.Low);
            command.Parameters["$close"].Value = CryptoText(bar.Close);
            command.Parameters["$volume"].Value = bar.Volume is { } v ? CryptoText(v) : DBNull.Value;
            command.ExecuteNonQuery();
        }
        Execute(c, tx, "UPDATE crypto_settings SET revision=revision+1 WHERE id=1");
    }

    private const string CryptoRunColumns = "id, request, revision, rule, settings, created";
    private static T CryptoJson<T>(string json) where T : class => JsonSerializer.Deserialize<T>(json)
        ?? throw new InvalidDataException("Ongeldige gegevens voor de cryptomonitor.");
    private static CryptoRunInfo CryptoRunMetadata(SqliteDataReader r) => new(Guid.Parse(r.GetString(0)), CryptoJson<CryptoReplayRequest>(r.GetString(1)),
        r.GetInt64(2), r.GetInt32(3), CryptoJson<CryptoRules>(r.GetString(4)), DateTimeOffset.ParseExact(r.GetString(5), "O", CultureInfo.InvariantCulture));

    public CryptoCatalog ReadCryptoCatalog()
    {
        using var c = Open(_path, true);
        using var tx = c.BeginTransaction(deferred: true);
        RequireCrypto(c, tx);
        var series = new List<CryptoSeries>();
        using (var command = CryptoCommand(c, tx, "SELECT DISTINCT source,pair FROM crypto_candles ORDER BY source,pair"))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) series.Add(new(reader.GetString(0), (CryptoPair)reader.GetInt32(1)));
        var runs = new List<CryptoRunInfo>();
        using (var command = CryptoCommand(c, tx, $"SELECT {CryptoRunColumns} FROM crypto_runs ORDER BY created DESC, id"))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) runs.Add(CryptoRunMetadata(reader));
        return new(series.ToArray(), runs.ToArray());
    }

    public CryptoRun RunCrypto(CryptoReplayRequest request, DateTimeOffset now)
    {
        using var c = Open(_path);
        using var tx = c.BeginTransaction();
        var revision = RequireCrypto(c, tx);
        var serialized = JsonSerializer.Serialize(request);
        using (var find = CryptoCommand(c, tx, "SELECT id FROM crypto_runs WHERE request=$request AND revision=$revision AND rule=$rule",
            ("$request", serialized), ("$revision", revision), ("$rule", CryptoReplay.RuleVersion)))
            if (find.ExecuteScalar() is string previous) return LoadCryptoRun(c, tx, Guid.Parse(previous));

        var bars = CryptoCandles(c, tx, request.Series, revision).ToArray();
        var reference = request.Series.Pair == CryptoPair.EthUsd ? CryptoCandles(c, tx, request.Series with { Pair = CryptoPair.BtcUsd }, revision).ToArray() : [];
        var result = CryptoReplay.Run(request, bars, reference);
        var info = new CryptoRunInfo(Guid.NewGuid(), request, revision, CryptoReplay.RuleVersion, CryptoReplay.Rules, now.ToUniversalTime());
        using var insert = CryptoCommand(c, tx, "INSERT INTO crypto_runs VALUES($id,$request,$revision,$rule,$settings,$created,$result)",
            ("$id", info.Id.ToString()), ("$request", serialized), ("$revision", revision), ("$rule", info.RuleVersion),
            ("$settings", JsonSerializer.Serialize(info.Rules)), ("$created", info.CreatedUtc.ToString("O", CultureInfo.InvariantCulture)),
            ("$result", JsonSerializer.Serialize(result)));
        insert.ExecuteNonQuery();
        tx.Commit();
        return WithCryptoChart(info, result, bars);
    }

    public CryptoTrendSnapshot? ReadCryptoTrend(CryptoSeries series)
    {
        using var c = Open(_path, true);
        using var tx = c.BeginTransaction(deferred: true);
        RequireCrypto(c, tx);
        using var command = CryptoCommand(c, tx, """
            SELECT day,open,high,low,close,volume FROM crypto_candles
            WHERE source=$source AND pair=$pair ORDER BY day DESC LIMIT $days
            """, ("$source", series.Source), ("$pair", (int)series.Pair), ("$days", CryptoTrend.HistoryDays));
        using var reader = command.ExecuteReader();
        var bars = new List<CryptoCandle>();
        while (reader.Read()) bars.Add(CryptoBar(reader));
        bars.Reverse();
        return CryptoTrend.Describe(bars);
    }

    public CryptoRun ReadCryptoRun(Guid id)
    {
        using var c = Open(_path, true);
        using var tx = c.BeginTransaction(deferred: true);
        RequireCrypto(c, tx);
        return LoadCryptoRun(c, tx, id);
    }

    private static CryptoRun LoadCryptoRun(SqliteConnection c, SqliteTransaction tx, Guid id)
    {
        CryptoRunInfo info;
        CryptoReplayResult replay;
        using (var command = CryptoCommand(c, tx, $"SELECT {CryptoRunColumns}, result FROM crypto_runs WHERE id=$id", ("$id", id.ToString())))
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) throw new InvalidOperationException("De replay is niet beschikbaar.");
            info = CryptoRunMetadata(reader);
            replay = CryptoJson<CryptoReplayResult>(reader.GetString(6));
        }
        return WithCryptoChart(info, replay, CryptoCandles(c, tx, info.Request.Series, info.DataRevision));
    }

    private static CryptoRun WithCryptoChart(CryptoRunInfo info, CryptoReplayResult result, IEnumerable<CryptoCandle> bars) =>
        new(info, result, bars.Where(c => c.Day >= result.From && c.Day <= result.Through).ToArray());

    private static void ValidateCryptoBackup(SqliteConnection c)
    {
        var (_, revision) = CryptoState(c);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        using (var command = CryptoCommand(c, null, "SELECT source,pair,day,open,high,low,close,volume,revision FROM crypto_candles"))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
            {
                var bar = CryptoBar(reader, 2);
                if (!CryptoSeries.ValidSource(reader.GetString(0)) || !Enum.IsDefined((CryptoPair)reader.GetInt32(1)) ||
                    bar.Day < CryptoMarket.Earliest || bar.Day >= today || !CryptoMarket.Valid(bar) ||
                    reader.GetInt64(8) <= 0 || reader.GetInt64(8) > revision)
                    throw new InvalidDataException("Ongeldige dagkoers in de back-up.");
            }
        using var runs = CryptoCommand(c, null, $"SELECT {CryptoRunColumns}, result FROM crypto_runs");
        using var saved = runs.ExecuteReader();
        while (saved.Read())
        {
            var info = CryptoRunMetadata(saved);
            var replay = CryptoJson<CryptoReplayResult>(saved.GetString(6));
            if (info.Request?.Series is not { } series || !CryptoSeries.ValidSource(series.Source) || !Enum.IsDefined(series.Pair) ||
                !Enum.IsDefined(info.Request.Window) || info.Rules == null || info.DataRevision <= 0 || info.DataRevision > revision ||
                replay.OutcomeDays is not { Length: > 0 } || replay.OutcomeDays.Any(d => d <= 0 || d % 7 != 0) ||
                replay.From < CryptoMarket.Earliest || replay.Through >= today || replay.From > replay.Through || replay.EvaluatedDays < 0 ||
                replay.Observations == null || replay.Observations.Any(o => o?.Signal?.Evidence == null || o.Outcomes == null ||
                    o.Signal.Day < replay.From || o.Signal.Day > replay.Through || o.Signal.Evidence.Any(e => e == null) || o.Outcomes.Any(v => v == null)))
                throw new InvalidDataException("Ongeldige replay in de back-up.");
        }
    }

    private static void RestoreCrypto(SqliteConnection c, SqliteTransaction tx, SqliteConnection source)
    {
        Execute(c, tx, "DELETE FROM crypto_runs; DELETE FROM crypto_candles; UPDATE crypto_settings SET enabled=0,revision=0 WHERE id=1;");
        var version = Version(source);
        RestoreCryptoSync(c, tx, source, version);
        if (version < 25) return;
        Execute(c, tx, "DELETE FROM crypto_settings;");
        foreach (var (table, columns) in new[] { ("crypto_settings", "id,enabled,revision"), ("crypto_candles", "source,pair,day,open,high,low,close,volume,revision"),
            ("crypto_runs", CryptoRunColumns + ",result") })
            CopyCryptoTable(c, tx, source, table, columns);
    }

    private static void CopyCryptoTable(SqliteConnection c, SqliteTransaction tx, SqliteConnection source, string table, string columns)
    {
        using var select = CryptoCommand(source, null, $"SELECT {columns} FROM {table}");
        using var reader = select.ExecuteReader();
        var names = Enumerable.Range(0, reader.FieldCount).Select(i => "$c" + i).ToArray();
        using var insert = CryptoCommand(c, tx, $"INSERT INTO {table} ({columns}) VALUES ({string.Join(',', names)})");
        foreach (var name in names) insert.Parameters.AddWithValue(name, DBNull.Value);
        while (reader.Read())
        {
            for (var i = 0; i < names.Length; i++) insert.Parameters[i].Value = reader.GetValue(i);
            insert.ExecuteNonQuery();
        }
    }
}
