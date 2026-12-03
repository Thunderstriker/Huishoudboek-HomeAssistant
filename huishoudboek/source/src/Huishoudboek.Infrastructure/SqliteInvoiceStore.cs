using System.Text.Json;
using Huishoudboek.Core;
using Microsoft.Data.Sqlite;

namespace Huishoudboek.Infrastructure;

public sealed partial class SqliteHouseholdStore
{
    private static void CreateInvoiceTable(SqliteConnection connection, SqliteTransaction tx) => Execute(connection, tx,
        "CREATE TABLE IF NOT EXISTS payable_invoices (id INTEGER PRIMARY KEY CHECK(id=1), state TEXT NOT NULL)");

    private static InvoiceData ReadInvoices(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT state FROM payable_invoices WHERE id=1";
        if (command.ExecuteScalar() is not string json) return new();
        try
        {
            var data = JsonSerializer.Deserialize<InvoiceData>(json) ?? throw new InvalidDataException("Factuurgegevens ontbreken.");
            var invoiceIds = data.Invoices.Select(i => i.Id).ToHashSet();
            var providerIds = data.Providers.Select(p => p.Id).ToHashSet();
            var bankLinks = data.Invoices.Where(i => i.BankTransactionId != null).ToArray();
            if (invoiceIds.Count != data.Invoices.Count || providerIds.Count != data.Providers.Count ||
                bankLinks.Any(i => i.PaidOn == null || i.BankTransactionId == Guid.Empty) ||
                bankLinks.Select(i => i.BankTransactionId).Distinct().Count() != bankLinks.Length ||
                data.Messages.Select(m => (m.Mailbox, m.MessageId)).Distinct().Count() != data.Messages.Count ||
                data.Providers.Any(p => !PayableInvoices.ValidPortal(p.Portal) || string.IsNullOrWhiteSpace(p.Name)) ||
                data.Messages.Any(m => m.InvoiceIds.Any(id => !invoiceIds.Contains(id)) || m.Registered && (m.Ignored || m.InvoiceIds.Count == 0)) ||
                data.ReminderMarks.Any(m => !invoiceIds.Contains(m.InvoiceId)) ||
                data.Mail.IntervalMinutes is < 1 or > 1440 || data.Mail.PaidLabel is not ("Betaald" or "Paid") ||
                data.Reminders.DaysBefore is < 1 or > 30 || data.Mail.Senders?.Any(s => s.ProviderId is { } id && !providerIds.Contains(id)) == true)
                throw new InvalidDataException("De factuurgegevens bevatten ongeldige koppelingen of instellingen.");
            foreach (var invoice in data.Invoices) PayableInvoices.Confirm(data, invoice);
            if (data.Mail.Senders is { } senders) data.Mail = data.Mail with { Senders = senders.Select(InvoiceLinkPolicy.Normalize).ToArray() };
            return data;
        }
        catch (Exception ex) when (ex is JsonException or NullReferenceException or InvalidOperationException or ArgumentException)
        { throw new InvalidDataException("De factuurgegevens zijn ongeldig."); }
    }

    public InvoiceData LoadInvoices()
    {
        using var connection = Open(_path, true);
        return ReadInvoices(connection);
    }

    public void SaveInvoices(InvoiceData data)
    {
        using var connection = Open(_path);
        using var tx = connection.BeginTransaction();
        WriteInvoices(connection, tx, data);
        tx.Commit();
    }

    private static void WriteInvoices(SqliteConnection connection, SqliteTransaction tx, InvoiceData data)
    {
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "INSERT OR REPLACE INTO payable_invoices (id,state) VALUES (1,$state)";
        command.Parameters.AddWithValue("$state", JsonSerializer.Serialize(data));
        command.ExecuteNonQuery();
    }

    private static void RestoreInvoices(SqliteConnection connection, SqliteTransaction tx, SqliteConnection source)
    {
        var data = Version(source) >= 27 ? ReadInvoices(source) : new();
        data.Mail = data.Mail with { Enabled = false };
        data.Reminders = data.Reminders with { Enabled = false };
        WriteInvoices(connection, tx, data);
    }
}
