using Huishoudboek.Core;

namespace Huishoudboek.Web;

public sealed record InvoiceOverview(Guid Generation, InvoiceData Data, InvoiceBankEvidence Bank);
public sealed record InvoiceScan(IReadOnlyList<InvoicePage> Pages, string DocumentHash, string Warning);
public sealed record InvoiceSyncStatus(bool CredentialsPresent, DateTimeOffset? LastScan, string MailError, string ReminderError);

public enum InvoiceMenuDeadline { None, Soon, Due }

public readonly record struct InvoiceMenuStatus(bool HasNew, InvoiceMenuDeadline Deadline)
{
    public static InvoiceMenuStatus From(InvoiceData data, DateOnly today)
    {
        var unpaid = data.Invoices.Where(i => i.PaidOn == null);
        var hasNew = unpaid.Any(i => i.IsNew) || data.Messages.Any(m => m.IsNew && !m.Registered && !m.Ignored);
        var days = unpaid.Min(i => i.DueDate?.DayNumber) - today.DayNumber;
        var deadline = days <= 0 ? InvoiceMenuDeadline.Due :
            days <= data.Reminders.DaysBefore ? InvoiceMenuDeadline.Soon : InvoiceMenuDeadline.None;
        return new(hasNew, deadline);
    }
}

public interface IInvoiceAdministration
{
    Task<InvoiceOverview> ReadAsync();
    Task<InvoiceMenuStatus> ReadMenuAsync();
    Task<bool> MarkViewedAsync(InvoiceOverview overview);
    Task<InvoiceScan> ScanAsync(Stream source, string name, CancellationToken token);
    Task SaveAsync(Guid generation, IReadOnlyList<PayableInvoice> invoices, string? mailbox = null, string? messageId = null, bool keepSeparate = false);
    Task IgnoreAsync(Guid generation, string mailbox, string messageId);
    Task EditAsync(Guid generation, PayableInvoice previous, PayableInvoice invoice);
    Task MarkPaidAsync(Guid generation, Guid id);
    Task LinkBankPaymentAsync(Guid generation, PayableInvoice previous, Guid? transactionId);
    Task DeletePaidAsync(Guid generation, Guid id);
    Task SaveProviderAsync(Guid generation, InvoiceProvider provider, InvoiceProvider? previous = null);
    Task DeleteProviderAsync(Guid generation, InvoiceProvider provider);
    Task SaveMailSettingsAsync(Guid generation, InvoiceMailSettings settings);
    Task SaveSenderAsync(Guid generation, InvoiceSender? previous, InvoiceSender sender);
    Task DeleteSenderAsync(Guid generation, InvoiceSender sender);
    Task ConnectAsync(Guid generation, string mailbox, Stream source);
    Task DisconnectAsync(Guid generation);
    Task<InvoiceSyncStatus> StatusAsync();
    Task SyncAsync();
    Task RecheckAsync(Guid generation, string mailbox, string messageId, CancellationToken token);
    Task SaveRemindersAsync(Guid generation, InvoiceReminderSettings settings);
    Task TestReminderAsync();
}
