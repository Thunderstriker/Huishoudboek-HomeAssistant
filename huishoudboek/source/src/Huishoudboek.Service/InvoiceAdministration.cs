using System.Security.Cryptography;
using Huishoudboek.Core;
using Huishoudboek.Infrastructure;
using Huishoudboek.Web;
using Microsoft.AspNetCore.Components.Authorization;

namespace Huishoudboek.Service;

internal sealed class InvoiceAdministration(AdministrationCoordinator coordinator, ReceiptRecognition recognition, InvoiceGmailSync gmail,
    InvoiceReminders reminders, AuthenticationStateProvider authentication, WebsiteSessions sessions) : IInvoiceAdministration
{
    private async Task AuthorizeAsync()
    {
        if (!sessions.Valid((await authentication.GetAuthenticationStateAsync()).User)) throw new UnauthorizedAccessException();
    }

    public async Task<InvoiceOverview> ReadAsync()
    {
        await AuthorizeAsync();
        var (generation, data) = coordinator.ReadInvoices();
        return new(generation, data, coordinator.InvoiceBankMatches(data.Invoices));
    }

    public async Task<InvoiceMenuStatus> ReadMenuAsync()
    {
        await AuthorizeAsync();
        return InvoiceMenuStatus.From(coordinator.ReadInvoices().Data, DateOnly.FromDateTime(DateTime.Today));
    }

    public async Task<bool> MarkViewedAsync(InvoiceOverview overview)
    {
        var invoiceIds = overview.Data.Invoices.Where(i => i.IsNew).Select(i => i.Id).ToHashSet();
        var messageIds = overview.Data.Messages.Where(m => m.IsNew).Select(m => (m.Mailbox, m.MessageId)).ToHashSet();
        if (invoiceIds.Count == 0 && messageIds.Count == 0) return false;

        await AuthorizeAsync();
        var changed = false;
        coordinator.UpdateInvoices(overview.Generation, data =>
        {
            for (var index = 0; index < data.Invoices.Count; index++)
            {
                var invoice = data.Invoices[index];
                if (!invoice.IsNew || !invoiceIds.Contains(invoice.Id)) continue;
                data.Invoices[index] = invoice with { IsNew = false };
                changed = true;
            }
            for (var index = 0; index < data.Messages.Count; index++)
            {
                var message = data.Messages[index];
                if (!message.IsNew || !messageIds.Contains((message.Mailbox, message.MessageId))) continue;
                data.Messages[index] = message with { IsNew = false };
                changed = true;
            }
            return changed;
        });
        return changed;
    }

    public async Task<InvoiceScan> ScanAsync(Stream source, string name, CancellationToken token)
    {
        await AuthorizeAsync();
        return await ReadDocumentAsync(recognition, ReceiptDocuments.Create(Guid.Empty, name,
            await ReadLimitedAsync(source, PurchaseReceipts.MaximumDocumentBytes, token)), token);
    }

    internal static string DocumentHash(ReceiptDocument document) => Convert.ToHexString(SHA256.HashData(document.Content));

    internal static async Task<InvoiceScan> ReadDocumentAsync(ReceiptRecognition recognition, ReceiptDocument document, CancellationToken token, string? hash = null)
    {
        var (pages, state) = await recognition.ReadInvoicePagesAsync(document, token);
        var warning = state == ReceiptRecognitionState.Recognized ? "" : "Het document is niet volledig leesbaar. Controleer het origineel of vul de gegevens zelf in.";
        return new(pages.Select((text, index) => new InvoicePage($"{document.Name} · pagina {index + 1}", text)).ToArray(),
            hash ?? DocumentHash(document), warning);
    }

    internal static async Task<byte[]> ReadLimitedAsync(Stream source, long limit, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        var bytes = new byte[81920];
        int count;
        while ((count = await source.ReadAsync(bytes, token)) > 0)
        {
            if (buffer.Length + count > limit) throw new InvalidDataException("Het bestand is groter dan de toegestane limiet.");
            buffer.Write(bytes, 0, count);
        }
        return buffer.ToArray();
    }

    public async Task SaveAsync(Guid generation, IReadOnlyList<PayableInvoice> invoices, string? mailbox, string? messageId, bool keepSeparate)
    {
        await AuthorizeAsync();
        if (invoices.Count is < 1 or > 12) throw new InvalidOperationException("Registreer één tot twaalf facturen per keer.");
        Change(generation, data =>
        {
            var index = messageId == null ? -1 : PendingMessage(data, mailbox!, messageId);
            var ids = invoices.Select(i => Register(data, i, keepSeparate)).Distinct().ToList();
            if (index >= 0) data.Messages[index] = data.Messages[index] with
            { Registered = true, Proposals = [], InvoiceIds = ids, ReviewReason = "", IsNew = false, ReadApplied = false };
        });
        if (messageId != null) await gmail.SyncPendingAsync(generation, m => m.Mailbox == mailbox && m.MessageId == messageId);
    }

    internal static Guid Register(InvoiceData data, PayableInvoice proposal, bool keepSeparate = false)
    {
        var invoice = PayableInvoices.Confirm(data, proposal with { PaidOn = null, BankTransactionId = null });
        var previous = data.Invoices.FirstOrDefault(i => i.Id == invoice.Id);
        if (previous != null) return previous.Id;
        var matches = data.Invoices.Where(i => PayableInvoices.SameIdentity(i, invoice)).ToArray();
        if (!keepSeparate && matches.Length > 0)
        {
            if (matches.Length == 1 && PayableInvoices.SamePayment(matches[0], invoice)) return matches[0].Id;
            throw new InvalidOperationException("Er bestaat al een factuur met dit kenmerk maar andere betaalgegevens. Controleer de bestaande factuur of bevestig dat dit een aparte factuur is.");
        }
        data.Invoices.Add(invoice with { IsNew = true });
        return invoice.Id;
    }

    public async Task IgnoreAsync(Guid generation, string mailbox, string messageId)
    {
        await AuthorizeAsync();
        Change(generation, data =>
        {
            var index = PendingMessage(data, mailbox, messageId);
            data.Messages[index] = data.Messages[index] with { Ignored = true, Proposals = [], ReviewReason = "", IsNew = false };
        });
    }

    internal static int PendingMessage(InvoiceData data, string mailbox, string messageId)
    {
        var index = data.Messages.FindIndex(m => m.Mailbox == mailbox && m.MessageId == messageId && !m.Registered && !m.Ignored);
        if (index < 0) throw new InvalidOperationException("Dit bericht is al afgehandeld. Vernieuw de lijst.");
        return index;
    }

    public async Task EditAsync(Guid generation, PayableInvoice previous, PayableInvoice invoice)
    {
        await AuthorizeAsync();
        await reminders.EditAsync(generation, previous, invoice);
    }

    public async Task MarkPaidAsync(Guid generation, Guid id)
    {
        await AuthorizeAsync();
        await reminders.MarkPaidAsync(generation, id);
        await gmail.SyncPendingAsync(generation, m => m.InvoiceIds.Contains(id));
    }

    public async Task LinkBankPaymentAsync(Guid generation, PayableInvoice previous, Guid? transactionId)
    {
        await AuthorizeAsync();
        await reminders.LinkBankPaymentAsync(generation, previous, transactionId);
        if (transactionId != null) await gmail.SyncPendingAsync(generation, m => m.InvoiceIds.Contains(previous.Id));
    }

    public async Task DeletePaidAsync(Guid generation, Guid id)
    {
        await AuthorizeAsync();
        Change(generation, data =>
        {
            var invoice = data.Invoices.FirstOrDefault(i => i.Id == id && i.PaidOn != null)
                ?? throw new InvalidOperationException("Alleen een betaalde factuur kan worden verwijderd.");
            data.Invoices.Remove(invoice);
            data.ReminderMarks.RemoveAll(m => m.InvoiceId == id);
            for (var index = 0; index < data.Messages.Count; index++)
            {
                var message = data.Messages[index];
                if (!message.InvoiceIds.Contains(id)) continue;
                var remaining = message.InvoiceIds.Where(invoiceId => invoiceId != id).ToList();
                data.Messages[index] = remaining.Count > 0 ? message with { InvoiceIds = remaining } : message with
                {
                    InvoiceIds = [], Registered = false, IsNew = true, ReadApplied = false, PaidLabelApplied = "",
                    ReviewReason = "De gekoppelde factuur is verwijderd. Controleer het bericht om het opnieuw te registreren.",
                    Proposals = [new(invoice with { Id = Guid.NewGuid(), PaidOn = null, BankTransactionId = null, IsNew = false }, [])]
                };
            }
        });
    }

    public async Task SaveProviderAsync(Guid generation, InvoiceProvider provider, InvoiceProvider? previous = null)
    {
        await AuthorizeAsync();
        provider = provider with { Name = provider.Name.Trim(), Portal = provider.Portal.Trim() };
        if (provider.Name.Length is 0 or > 120 || provider.Name.Any(char.IsControl) || provider.Portal.Length > 1000 || !PayableInvoices.ValidPortal(provider.Portal))
            throw new InvalidOperationException("Vul een naam en het officiële HTTPS-betaalportaal in.");
        Change(generation, data =>
        {
            var index = data.Providers.FindIndex(p => p.Id == provider.Id);
            if (previous != null && (index < 0 || data.Providers[index] != previous)) throw new AdministrationConflictException();
            if (data.Providers.Any(p => p.Id != provider.Id && string.Equals(p.Name, provider.Name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Een aanbieder met die naam bestaat al.");
            if (index < 0) data.Providers.Add(provider);
            else data.Providers[index] = provider;
        });
    }

    public async Task DeleteProviderAsync(Guid generation, InvoiceProvider provider)
    {
        await AuthorizeAsync();
        Change(generation, data =>
        {
            if (!data.Providers.Remove(provider)) throw new AdministrationConflictException();
            for (var index = 0; index < data.Invoices.Count; index++)
            {
                var invoice = data.Invoices[index];
                if (invoice.ProviderId == provider.Id)
                    data.Invoices[index] = invoice with { ProviderId = null, Issuer = string.IsNullOrWhiteSpace(invoice.Issuer) ? provider.Name : invoice.Issuer };
            }
            if (data.Mail.Senders is { } senders)
                data.Mail = data.Mail with { Senders = senders.Select(s => s.ProviderId == provider.Id ? s with { ProviderId = null } : s).ToArray() };
            for (var index = 0; index < data.Messages.Count; index++)
                data.Messages[index] = InvoiceGmailSync.RemoveUnavailablePortals(data, data.Messages[index]);
        });
    }

    public async Task SaveMailSettingsAsync(Guid generation, InvoiceMailSettings settings)
    {
        await AuthorizeAsync();
        await gmail.ConfigureAsync(generation, settings);
    }

    public async Task SaveSenderAsync(Guid generation, InvoiceSender? previous, InvoiceSender sender)
    {
        await AuthorizeAsync();
        await gmail.SaveSenderAsync(generation, previous, sender);
    }

    public async Task DeleteSenderAsync(Guid generation, InvoiceSender sender)
    {
        await AuthorizeAsync();
        await gmail.DeleteSenderAsync(generation, sender);
    }

    public async Task ConnectAsync(Guid generation, string mailbox, Stream source)
    {
        await AuthorizeAsync();
        await gmail.ConnectAsync(generation, mailbox, await ReadLimitedAsync(source, 16384, CancellationToken.None));
    }

    public async Task DisconnectAsync(Guid generation)
    {
        await AuthorizeAsync();
        await gmail.DisconnectAsync(generation);
    }

    public async Task<InvoiceSyncStatus> StatusAsync()
    {
        await AuthorizeAsync();
        return new(gmail.HasCredentials, gmail.LastScan, gmail.Error, reminders.Error);
    }

    public async Task SyncAsync()
    {
        await AuthorizeAsync();
        await gmail.RunAsync(manual: true, CancellationToken.None);
    }

    public async Task RecheckAsync(Guid generation, string mailbox, string messageId, CancellationToken token)
    {
        await AuthorizeAsync();
        await gmail.RecheckAsync(generation, mailbox, messageId, token);
    }

    public async Task SaveRemindersAsync(Guid generation, InvoiceReminderSettings settings)
    {
        await AuthorizeAsync();
        await reminders.ConfigureAsync(generation, settings);
    }

    public async Task TestReminderAsync()
    {
        await AuthorizeAsync();
        await reminders.TestAsync();
    }

    private void Change(Guid generation, Action<InvoiceData> action)
    {
        if (!coordinator.UpdateInvoices(generation, data => { action(data); return true; })) throw new AdministrationConflictException();
    }
}
