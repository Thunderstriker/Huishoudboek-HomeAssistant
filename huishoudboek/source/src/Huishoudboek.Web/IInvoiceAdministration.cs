using Huishoudboek.Core;

namespace Huishoudboek.Web;

public sealed record InvoiceOverview(Guid Generation, InvoiceData Data, InvoiceBankEvidence Bank);
public sealed record InvoiceScan(IReadOnlyList<InvoicePage> Pages, string DocumentHash, string Warning);
public sealed record InvoiceSyncStatus(bool CredentialsPresent, DateTimeOffset? LastScan, string MailError, string ReminderError);

public interface IInvoiceAdministration
{
    Task<InvoiceOverview> ReadAsync();
    Task<InvoiceScan> ScanAsync(Stream source, string name, CancellationToken token);
    Task SaveAsync(Guid generation, IReadOnlyList<PayableInvoice> invoices, string? mailbox = null, string? messageId = null, bool keepSeparate = false);
    Task IgnoreAsync(Guid generation, string mailbox, string messageId);
    Task EditAsync(Guid generation, PayableInvoice previous, PayableInvoice invoice);
    Task MarkPaidAsync(Guid generation, Guid id);
    Task SaveProviderAsync(Guid generation, InvoiceProvider provider);
    Task SaveMailSettingsAsync(Guid generation, InvoiceMailSettings settings);
    Task ConnectAsync(Guid generation, string mailbox, Stream source);
    Task DisconnectAsync(Guid generation);
    Task<InvoiceSyncStatus> StatusAsync();
    Task SyncAsync();
    Task SaveRemindersAsync(Guid generation, InvoiceReminderSettings settings);
    Task TestReminderAsync();
}
