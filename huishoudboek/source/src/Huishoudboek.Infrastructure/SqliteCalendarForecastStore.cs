using System.Globalization;
using System.Text.Json;
using Huishoudboek.Core;
using Microsoft.Data.Sqlite;

namespace Huishoudboek.Infrastructure;

public sealed partial class SqliteHouseholdStore
{
    private static void CreateCalendarForecastTable(SqliteConnection connection, SqliteTransaction tx) => Execute(connection, tx, """
        CREATE TABLE IF NOT EXISTS calendar_forecast_days (
            account_id TEXT NOT NULL, target_date TEXT NOT NULL, captured_on TEXT NOT NULL, forecast TEXT NOT NULL,
            PRIMARY KEY (account_id, target_date), CHECK (captured_on < target_date)
        ) WITHOUT ROWID
        """);

    private sealed record ForecastPayload(IReadOnlyList<SavedSpendingForecast> Spending, IReadOnlyList<SavedPaymentForecast> Payments);

    public CalendarForecastHistory LoadCalendarForecasts(Guid accountId, DateOnly from, DateOnly through, IEnumerable<DateOnly> relatedDates)
    {
        using var connection = Open(_path, true);
        using var tx = connection.BeginTransaction(deferred: true);
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT MIN(target_date) FROM calendar_forecast_days WHERE account_id=$account";
        command.Parameters.AddWithValue("$account", accountId.ToString());
        var firstDate = command.ExecuteScalar() is string date ? ParseDate(date) : (DateOnly?)null;
        var days = ReadCalendarForecasts(connection, tx, """
            WHERE account_id=$account AND ((target_date BETWEEN $from AND $through)
                OR target_date IN (SELECT value FROM json_each($related)))
            """, ("$account", accountId.ToString()), ("$from", IsoDate(from)), ("$through", IsoDate(through)),
            ("$related", JsonSerializer.Serialize(relatedDates.Distinct()))).ToList();
        return new(firstDate, days);
    }

    public void SaveCalendarForecasts(IReadOnlyList<SavedCalendarDay> days,
        IReadOnlySet<(Guid AccountId, DateOnly Due, Guid PaymentId)> knownPayments)
    {
        if (days.Count == 0) return;
        using var connection = Open(_path);
        using var tx = connection.BeginTransaction();
        var saved = ReadCalendarForecasts(connection, tx, "WHERE target_date BETWEEN $from AND $through",
            ("$from", IsoDate(days.Min(d => d.Date))), ("$through", IsoDate(days.Max(d => d.Date))))
            .ToDictionary(d => (d.AccountId, d.Date));
        using var command = CalendarForecastWriter(connection, tx);
        foreach (var day in days)
        {
            var previous = saved.GetValueOrDefault((day.AccountId, day.Date));
            if (previous != null && previous.CapturedOn > day.CapturedOn) continue;
            // An early booking can replace the live forecast before its due date. Keep the forecast
            // that existed before that booking, or before the learned target date passed.
            var retained = previous?.Payments.Where(p => p.LearnedDate <= day.CapturedOn ||
                knownPayments.Contains((day.AccountId, day.Date, p.PaymentId))).ToList() ?? [];
            var payments = retained.Concat(day.Payments.Where(p => retained.All(r => r.PaymentId != p.PaymentId))).ToList();
            WriteCalendarForecast(command, day with { Payments = payments });
        }
        tx.Commit();
    }

    private static SqliteCommand CalendarForecastWriter(SqliteConnection connection, SqliteTransaction tx)
    {
        var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO calendar_forecast_days (account_id, target_date, captured_on, forecast)
            VALUES ($account, $target, $captured, $forecast)
            ON CONFLICT(account_id,target_date) DO UPDATE SET captured_on=excluded.captured_on, forecast=excluded.forecast
            """;
        foreach (var parameter in new[] { "$account", "$target", "$captured", "$forecast" }) command.Parameters.Add(parameter, SqliteType.Text);
        return command;
    }

    private static void WriteCalendarForecast(SqliteCommand command, SavedCalendarDay day)
    {
        command.Parameters["$account"].Value = day.AccountId.ToString();
        command.Parameters["$target"].Value = IsoDate(day.Date);
        command.Parameters["$captured"].Value = IsoDate(day.CapturedOn);
        command.Parameters["$forecast"].Value = JsonSerializer.Serialize(new ForecastPayload(day.Spending, day.Payments));
        command.ExecuteNonQuery();
    }

    private static IEnumerable<SavedCalendarDay> ReadCalendarForecasts(SqliteConnection connection, SqliteTransaction? tx,
        string filter = "", params (string Name, string Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT account_id, target_date, captured_on, forecast FROM calendar_forecast_days " + filter;
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            SavedCalendarDay day;
            try
            {
                var payload = JsonSerializer.Deserialize<ForecastPayload>(reader.GetString(3));
                var account = Guid.Parse(reader.GetString(0));
                var target = ParseDate(reader.GetString(1));
                var captured = ParseDate(reader.GetString(2));
                if (payload?.Spending == null || payload.Payments == null || captured >= target ||
                    payload.Spending.Any(s => s == null || s.CategoryId == Guid.Empty || s.Name == null || s.Amount < 0 || s.LearnedAmount < 0 || s.LearningSamples < 0) ||
                    payload.Payments.Any(p => p == null || p.PaymentId == Guid.Empty || p.Name == null || p.Amount == 0 ||
                        p.MatchWindowDays is < 0 or > 31 || p.CapturedOn > captured || p.LearnedDate <= p.CapturedOn ||
                        p.LearnedAmount <= 0 || p.LearningSamples < 0 || p.TimingRule is { } rule && !Enum.IsDefined(rule)) ||
                    payload.Spending.Select(s => s.CategoryId).Distinct().Count() != payload.Spending.Count ||
                    payload.Payments.Select(p => p.PaymentId).Distinct().Count() != payload.Payments.Count)
                    throw new InvalidDataException("De bewaarde kalenderraming is ongeldig.");
                day = new(account, target, captured, payload.Spending, payload.Payments);
            }
            catch (Exception ex) when (ex is JsonException or FormatException)
            { throw new InvalidDataException("De bewaarde kalenderraming is ongeldig.", ex); }
            yield return day;
        }
    }

    private static void ValidateCalendarForecasts(SqliteConnection source, HouseholdData data)
    {
        var accounts = data.Accounts.Select(a => a.Id).ToHashSet();
        if (ReadCalendarForecasts(source, null).Any(d => !accounts.Contains(d.AccountId)))
            throw new InvalidDataException("De bewaarde kalenderraming hoort niet bij een rekening in deze administratie.");
    }

    private static void RestoreCalendarForecasts(SqliteConnection connection, SqliteTransaction tx, SqliteConnection source)
    {
        Execute(connection, tx, "DELETE FROM calendar_forecast_days");
        if (Version(source) < 28) return;
        using var command = CalendarForecastWriter(connection, tx);
        foreach (var day in ReadCalendarForecasts(source, null)) WriteCalendarForecast(command, day);
    }

    private static string IsoDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static DateOnly ParseDate(string date) => DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
}
