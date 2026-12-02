using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Huishoudboek.Core;
using Huishoudboek.Infrastructure;
using Huishoudboek.Web;
using MimeKit;
using MimeKit.Text;

namespace Huishoudboek.Service;

internal sealed class InvoiceGmailSync(AdministrationCoordinator coordinator, ReceiptRecognition recognition, InvoiceGmailClient client,
    InvoiceForwarding forwarding, HomeAssistantOptions host)
{
    private sealed record Connection(string Mailbox, InvoiceGmailCredentials Credentials);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string CredentialPath => Path.Combine(coordinator.DirectoryPath, "invoice-gmail-private.json");
    public bool HasCredentials => File.Exists(CredentialPath);
    public DateTimeOffset? LastScan { get; private set; }
    public string Error { get; private set; } = "";

    public async Task ConnectAsync(Guid generation, string mailbox, byte[] json)
    {
        EnsureHomeAssistant();
        mailbox = PayableInvoices.Address(mailbox);
        if (!mailbox.EndsWith("@gmail.com", StringComparison.Ordinal)) throw new InvalidOperationException("Vul het afzonderlijke @gmail.com-facturenadres in.");
        InvoiceGmailCredentials? credentials;
        try { credentials = JsonSerializer.Deserialize<InvoiceGmailCredentials>(json, Json); }
        catch (JsonException) { credentials = null; }
        if (credentials is null || !SafeCredential(credentials.ClientId) || !SafeCredential(credentials.ClientSecret) || !SafeCredential(credentials.RefreshToken) ||
            !credentials.ClientId.EndsWith(".apps.googleusercontent.com", StringComparison.Ordinal))
            throw new InvalidOperationException("Kies het autorisatiebestand dat het Gmail-hulpscript heeft gemaakt.");
        await _gate.WaitAsync();
        try
        {
            await client.AuthenticateAsync(credentials, mailbox, CancellationToken.None);
            var temp = CredentialPath + ".new";
            try
            {
                var options = new FileStreamOptions { Access = FileAccess.Write, Mode = FileMode.CreateNew };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                File.Delete(temp);
                await using (var file = new FileStream(temp, options)) await JsonSerializer.SerializeAsync(file, new Connection(mailbox, credentials), Json);
                Change(generation, data =>
                {
                    data.Mail = data.Mail with { Mailbox = mailbox, Enabled = false };
                    return true;
                });
                File.Move(temp, CredentialPath, overwrite: true);
            }
            finally { File.Delete(temp); }
            LastScan = null;
            Error = "";
        }
        catch (OperationCanceledException) { throw new InvalidOperationException("Google antwoordde niet op tijd."); }
        catch (HttpRequestException) { throw new InvalidOperationException("De verbinding met Google is niet gelukt."); }
        finally { _gate.Release(); }
    }

    private static bool SafeCredential(string? value) => value is { Length: > 0 and <= 4096 } && value.All(c => !char.IsControl(c) && !char.IsWhiteSpace(c));

    public async Task ConfigureAsync(Guid generation, InvoiceMailSettings settings)
    {
        EnsureHomeAssistant();
        var addresses = (settings.Forwarders ?? []).Select(PayableInvoices.Address).Distinct().ToArray();
        if (settings.IntervalMinutes is < 1 or > 1440 || settings.PaidLabel is not ("Betaald" or "Paid") || addresses.Length > 100 ||
            addresses.Any(a => a.Length is 0 or > 254))
            throw new InvalidOperationException("Controleer de e-mailadressen, het label en het scaninterval (1–1440 minuten).");
        await _gate.WaitAsync();
        try
        {
            var connection = settings.Enabled ? LoadConnection() : null;
            Change(generation, data =>
            {
                if (addresses.Contains(data.Mail.Mailbox)) throw new InvalidOperationException("Voeg de facturenmailbox niet toe als doorstuuraccount.");
                if (settings.Enabled && (connection == null || connection.Mailbox != data.Mail.Mailbox))
                    throw new InvalidOperationException("Koppel eerst het afzonderlijke Gmail-account.");
                data.Mail = data.Mail with
                {
                    Enabled = settings.Enabled,
                    IntervalMinutes = settings.IntervalMinutes,
                    PaidLabel = settings.PaidLabel,
                    Forwarders = addresses
                };
                return true;
            });
            LastScan = null;
            Error = "";
        }
        finally { _gate.Release(); }
    }

    public Task SaveSenderAsync(Guid generation, InvoiceSender? previous, InvoiceSender sender)
    {
        sender = sender with { Address = PayableInvoices.Address(sender.Address), Issuer = sender.Issuer.Trim() };
        if (sender.Address.Length is 0 or > 254) throw new InvalidOperationException("Vul een geldig e-mailadres in.");
        if (sender.Issuer.Length > 200 || sender.Issuer.Any(char.IsControl)) throw new InvalidOperationException("Controleer de naam van de factuurafzender.");
        return ChangeSenderAsync(generation, previous, sender);
    }

    public Task DeleteSenderAsync(Guid generation, InvoiceSender sender) => ChangeSenderAsync(generation, sender, null);

    private async Task ChangeSenderAsync(Guid generation, InvoiceSender? previous, InvoiceSender? sender)
    {
        EnsureHomeAssistant();
        await _gate.WaitAsync();
        try
        {
            Change(generation, data =>
            {
                var senders = (data.Mail.Senders ?? []).ToList();
                var index = previous == null ? -1 : senders.IndexOf(previous);
                if (previous != null && index < 0)
                    throw new InvalidOperationException("Deze factuurafzender is intussen gewijzigd of verwijderd. Ververs de pagina en probeer opnieuw.");

                if (sender == null)
                {
                    senders.RemoveAt(index);
                }
                else
                {
                    if (sender.ProviderId is { } id && data.Providers.All(p => p.Id != id))
                        throw new InvalidOperationException("Kies een opgeslagen betaalportaal.");
                    if (senders.Where((_, position) => position != index).Any(s => s.Address == sender.Address))
                        throw new InvalidOperationException("Er bestaat al een factuurafzender met dit e-mailadres.");
                    if (index >= 0)
                    {
                        senders[index] = sender;
                    }
                    else
                    {
                        if (senders.Count >= 100) throw new InvalidOperationException("Je kunt maximaal 100 factuurafzenders opslaan.");
                        senders.Add(sender);
                    }
                }

                data.Mail = data.Mail with { Senders = senders.ToArray() };
                return true;
            });
        }
        finally { _gate.Release(); }
    }

    public async Task DisconnectAsync(Guid generation)
    {
        EnsureHomeAssistant();
        await _gate.WaitAsync();
        try
        {
            Change(generation, data => { data.Mail = data.Mail with { Mailbox = "", Enabled = false }; return true; });
            File.Delete(CredentialPath);
            LastScan = null;
            Error = "";
        }
        finally { _gate.Release(); }
    }

    public async Task RunAsync(bool manual, CancellationToken token)
    {
        if (!host.Enabled || !await _gate.WaitAsync(0, token)) return;
        try
        {
            var (generation, data) = coordinator.ReadInvoices();
            var settings = data.Mail;
            if (!settings.Enabled || !manual && LastScan is { } last && DateTimeOffset.UtcNow - last < TimeSpan.FromMinutes(settings.IntervalMinutes)) return;
            LastScan = DateTimeOffset.UtcNow;
            Error = "";
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(4));
            var connection = LoadConnection();
            if (connection == null || connection.Mailbox != settings.Mailbox) throw new InvalidOperationException("Koppel de facturenmailbox opnieuw.");
            var access = await client.AuthenticateAsync(connection.Credentials, settings.Mailbox, timeout.Token);
            await UpdateGmailAsync(generation, settings, access, timeout.Token);
            await ScanAsync(generation, data, access, timeout.Token);
            await UpdateGmailAsync(generation, settings, access, timeout.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { Error = "De Gmail-scan duurde te lang. Huishoudboek vervolgt de scan bij de volgende poging."; }
        catch (GmailRequestException ex) { Error = ex.Message; }
        catch (AdministrationConflictException) { }
        catch (Exception ex) when (ex is not OperationCanceledException) { Error = "Scannen of bijwerken van Gmail is niet gelukt. Controleer de koppeling en probeer opnieuw."; }
        finally { _gate.Release(); }
    }

    public async Task SyncPendingAsync(Guid generation, Func<InvoiceMailItem, bool> filter)
    {
        if (!host.Enabled || !await _gate.WaitAsync(0)) return;
        try
        {
            var snapshot = coordinator.ReadInvoices();
            var settings = snapshot.Data.Mail;
            if (snapshot.Generation != generation || !settings.Enabled) return;
            var pending = PendingUpdates(snapshot.Data, settings, filter).ToArray();
            if (pending.Length == 0) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var connection = LoadConnection();
            if (connection == null || connection.Mailbox != settings.Mailbox) throw new InvalidOperationException("Koppel de facturenmailbox opnieuw.");
            var access = await client.AuthenticateAsync(connection.Credentials, settings.Mailbox, timeout.Token);
            await ApplyUpdatesAsync(generation, settings, access, pending, timeout.Token);
        }
        catch (AdministrationConflictException) { }
        catch (GmailRequestException ex) { Error = ex.Message; }
        catch (Exception) { Error = "Gmail kon niet direct worden bijgewerkt. Huishoudboek probeert het opnieuw bij de volgende scan."; }
        finally { _gate.Release(); }
    }

    public async Task RecheckAsync(Guid generation, string mailbox, string messageId, CancellationToken token)
    {
        EnsureHomeAssistant();
        await _gate.WaitAsync(token);
        try
        {
            var snapshot = coordinator.ReadInvoices();
            if (snapshot.Generation != generation) throw new AdministrationConflictException();
            var data = snapshot.Data;
            if (!data.Mail.Enabled || data.Mail.Mailbox != mailbox)
                throw new InvalidOperationException("Schakel de scan voor deze facturenmailbox in om het bericht opnieuw te herkennen.");
            InvoiceAdministration.PendingMessage(data, mailbox, messageId);
            var connection = LoadConnection();
            if (connection == null || connection.Mailbox != mailbox) throw new InvalidOperationException("Koppel de facturenmailbox opnieuw.");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(4));
            var access = await client.AuthenticateAsync(connection.Credentials, mailbox, timeout.Token);
            GmailMessage message;
            try { message = await client.MessageAsync(access, messageId, timeout.Token); }
            catch (GmailRequestException ex) when (ex.Status == HttpStatusCode.NotFound)
            { throw new InvalidOperationException("Het oorspronkelijke bericht is niet meer beschikbaar in Gmail."); }
            if (message.Id != messageId) throw new InvalidDataException("Gmail gaf een ander bericht terug.");
            var item = await ReadMessageAsync(data, message, timeout.Token);
            StoreMessage(generation, item, recheck: true);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new InvalidOperationException("Opnieuw herkennen duurde te lang. Probeer het later opnieuw."); }
        catch (HttpRequestException)
        { throw new InvalidOperationException("De verbinding met Google is niet gelukt. Probeer het later opnieuw."); }
        catch (Exception ex) when (UnreadableMessage(ex))
        { throw new InvalidOperationException("Het bericht kon niet volledig worden gelezen. Open het origineel in Gmail."); }
        finally { _gate.Release(); }
        await SyncPendingAsync(generation, m => m.Mailbox == mailbox && m.MessageId == messageId);
    }

    private async Task ScanAsync(Guid generation, InvoiceData data, string access, CancellationToken token)
    {
        var seen = data.Messages.Where(m => m.Mailbox == data.Mail.Mailbox).Select(m => m.MessageId).ToHashSet(StringComparer.Ordinal);
        var scanned = 0;
        string? page = null;
        do
        {
            var batch = await client.ListAsync(access, page, token);
            foreach (var summary in batch.Messages ?? [])
            {
                if (!seen.Add(summary.Id)) continue;
                token.ThrowIfCancellationRequested();
                if (coordinator.ReadInvoices().Generation != generation) throw new AdministrationConflictException();
                InvoiceMailItem item;
                try
                {
                    var message = await client.MessageAsync(access, summary.Id, token);
                    item = await ReadMessageAsync(data, message, token);
                }
                catch (GmailRequestException ex) when (ex.Status == HttpStatusCode.NotFound) { continue; }
                catch (Exception ex) when (UnreadableMessage(ex))
                { item = new(data.Mail.Mailbox, summary.Id, "Gmail-bericht", "", "", "Het bericht kon niet volledig worden gelezen. Open het origineel in Gmail.", [], []); }
                StoreMessage(generation, item);
                if (++scanned == 20) return;
            }
            page = batch.NextPageToken;
        } while (!string.IsNullOrEmpty(page));
    }

    private static bool UnreadableMessage(Exception ex) =>
        ex is IOException or InvalidDataException or ParseException or FormatException or ArgumentException or RegexMatchTimeoutException;

    private async Task<InvoiceMailItem> ReadMessageAsync(InvoiceData data, GmailMessage result, CancellationToken token)
    {
        using var raw = new MemoryStream(InvoiceGmailClient.Decode(result.Raw ?? ""));
        var message = await MimeMessage.LoadAsync(raw, token);
        var outer = InvoiceForwarding.OuterSender(message);
        var alreadyRead = result.LabelIds is { } labels && !labels.Contains("UNREAD");
        var plain = message.TextBody;
        var body = plain ?? (message.HtmlBody is { } html ? TextFromHtml(html) : "");
        var (original, text) = InvoiceForwarding.ForwardedBody(body[..Math.Min(body.Length, ReceiptTextParser.MaximumTextLength)]);
        var trusted = await forwarding.TrustedAsync(message, outer, data.Mail, token);
        // A direct or automatically forwarded supplier message can suggest a portal for review.
        var senderAddress = original.Length == 0 && !trusted ? outer : original;
        var sender = data.Mail.Senders?.FirstOrDefault(s => string.Equals(s.Address, senderAddress, StringComparison.OrdinalIgnoreCase));
        var provider = data.Providers.SingleOrDefault(p => p.Id == sender?.ProviderId);
        var pdfs = message.BodyParts.OfType<MimePart>().Where(p => p.ContentType.IsMimeType("application", "pdf") ||
            p.FileName?.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) == true).Take(9).ToArray();
        var bodyPage = new InvoicePage("E-mailtekst", text);
        var proposals = new List<InvoiceProposal>();
        var incomplete = body.Length > ReceiptTextParser.MaximumTextLength || pdfs.Length > 8 ||
            message.Attachments.Any(a => a is MessagePart || a is MimePart p && !pdfs.Contains(p) &&
                (p.ContentType.MediaType != "image" || p.ContentDisposition?.IsAttachment == true));
        foreach (var pdf in pdfs.Take(8))
        {
            if (pdf.Content is not { Stream: { } source } content || source.Length > PurchaseReceipts.MaximumDocumentBytes * 2) { incomplete = true; continue; }
            using var file = new MemoryStream();
            await content.DecodeToAsync(file, token);
            try
            {
                var document = ReceiptDocuments.Create(Guid.Empty, "bijlage-" + (proposals.Count + 1) + ".pdf", file.ToArray());
                var scan = await InvoiceAdministration.ReadDocumentAsync(recognition, document, token);
                if (scan.Warning.Length > 0) incomplete = true;
                var pages = pdfs.Length == 1 ? scan.Pages.Append(bodyPage).ToArray() : scan.Pages.ToArray();
                proposals.Add(Prepare(InvoiceRecognition.Parse(pages, scan.DocumentHash), original, sender, provider, scan.Pages.FirstOrDefault()));
            }
            catch (InvalidDataException) { incomplete = true; }
        }
        var bodyProposal = Prepare(InvoiceRecognition.Parse([bodyPage]), original, sender, provider, null);
        if (proposals.Count == 0) proposals.Add(bodyProposal);
        else if (pdfs.Length > 1 && bodyProposal.Invoice.Amount > 0 && !proposals.Any(p => PayableInvoices.SameIdentity(p.Invoice, bodyProposal.Invoice) &&
            PayableInvoices.SamePayment(p.Invoice, bodyProposal.Invoice))) incomplete = true;
        var reason = !trusted ? "Het doorstuuraccount kon niet als vertrouwd worden vastgesteld. Controleer afzender en betaalgegevens." :
            incomplete ? "Een deel van de e-mail of bijlagen kon niet worden verwerkt. Controleer het origineel in Gmail." :
            plain == null && pdfs.Length == 0 && provider == null ? "Deze e-mail bevat alleen HTML en heeft geen herkend betaalportaal. Controleer de betaalgegevens." :
            proposals.Select(PaymentReviewReason).FirstOrDefault(r => r.Length > 0) ?? "";
        var subject = new string((message.Subject ?? "Gmail-bericht").Where(c => !char.IsControl(c)).Take(180).ToArray());
        return new(data.Mail.Mailbox, result.Id, subject, outer, original, reason, proposals, []) { ReadApplied = alreadyRead };
    }

    private static string TextFromHtml(string html)
    {
        var text = new StringBuilder();
        using var reader = new StringReader(html);
        var tokenizer = new HtmlTokenizer(reader);
        string? skip = null;
        while (text.Length <= ReceiptTextParser.MaximumTextLength && tokenizer.ReadNextToken(out var token))
        {
            if (token is HtmlTagToken tag)
            {
                var name = tag.Name.ToLowerInvariant();
                if (skip != null)
                {
                    if (tag.IsEndTag && name == skip) skip = null;
                }
                else if (!tag.IsEndTag && name is "head" or "script" or "style" or "template") skip = name;
                else if (name is "br" or "div" or "p" or "tr" or "li" or "table" or "blockquote") text.Append('\n');
                else if (name is "td" or "th") text.Append(' ');
            }
            else if (skip == null && token is HtmlDataToken { Kind: HtmlTokenKind.Data } data) text.Append(data.Data);
        }
        return text.ToString();
    }

    private static InvoiceProposal Prepare(InvoiceProposal proposal, string original, InvoiceSender? sender, InvoiceProvider? provider, InvoicePage? firstPage)
    {
        var invoice = proposal.Invoice;
        var candidates = proposal.Candidates.ToList();
        if (invoice.Issuer.Length == 0 && !candidates.Any(c => c.Field == InvoiceField.Issuer))
        {
            var name = string.IsNullOrWhiteSpace(sender?.Issuer) ? provider?.Name : sender.Issuer;
            var issuer = name is { Length: > 0 } ? new InvoiceCandidate(InvoiceField.Issuer, name, "Bekende factuurafzender", sender!.Address) :
                firstPage == null ? null : InvoiceRecognition.HeaderIssuer(firstPage);
            if (issuer == null && original.Length is > 0 and <= 200) issuer = new(InvoiceField.Issuer, original, "Vermelde oorspronkelijke afzender", original);
            if (issuer != null) { candidates.Add(issuer); invoice = invoice with { Issuer = issuer.Value }; }
        }
        if (provider != null) invoice = invoice with { ProviderId = provider.Id };
        return proposal with { Invoice = invoice, Candidates = candidates };
    }

    private static string PaymentReviewReason(InvoiceProposal proposal)
    {
        var invoice = proposal.Invoice;
        if (proposal.Warning.Length > 0) return proposal.Warning;
        if (invoice.Amount <= 0) return "Het te betalen bedrag is niet herkend.";
        if (invoice.DueDate == null) return "De vervaldatum is niet herkend.";
        if (invoice.Issuer.Length == 0) return "De factuurafzender is niet herkend.";
        if (invoice.ProviderId != null)
            return invoice.Iban.Length > 0 || invoice.Reference.Length > 0
                ? "Er is een betaalportaal gekoppeld en er zijn overschrijvingsgegevens gevonden. Kies de betaalroute."
                : "";
        return invoice.Iban.Length == 0 || invoice.Beneficiary.Length == 0
            ? "Er is geen gekoppeld betaalportaal en het IBAN of de rekeninghouder is niet herkend."
            : "";
    }

    private void StoreMessage(Guid generation, InvoiceMailItem item, bool recheck = false)
    {
        try { Change(generation, data => SaveMessage(data, item, recheck)); }
        catch (InvalidOperationException ex) when (ex is not AdministrationConflictException && item.ReviewReason.Length == 0)
        {
            Change(generation, data => SaveMessage(data, item with { ReviewReason = "Mogelijk dubbel of afwijkend. Vergelijk met de bestaande facturen." }, recheck));
        }
    }

    private static bool SaveMessage(InvoiceData data, InvoiceMailItem item, bool recheck)
    {
        var index = recheck ? InvoiceAdministration.PendingMessage(data, item.Mailbox, item.MessageId) : -1;
        if (!recheck && data.Messages.Any(m => m.Mailbox == item.Mailbox && m.MessageId == item.MessageId)) return false;
        item = RemoveUnavailablePortals(data, item);
        if (item.ReviewReason.Length == 0)
        {
            var ids = item.Proposals.Select(p => InvoiceAdministration.Register(data, p.Invoice)).Distinct().ToList();
            item = item with { Registered = true, Proposals = [], InvoiceIds = ids };
        }
        else item = item with { IsNew = !recheck || data.Messages[index].IsNew };
        if (recheck) data.Messages[index] = item;
        else data.Messages.Add(item);
        return true;
    }

    internal static InvoiceMailItem RemoveUnavailablePortals(InvoiceData data, InvoiceMailItem item)
    {
        List<InvoiceProposal>? revised = null;
        for (var index = 0; index < item.Proposals.Count; index++)
        {
            var proposal = item.Proposals[index];
            if (proposal.Invoice.ProviderId is not { } id || data.Providers.Any(p => p.Id == id)) continue;
            (revised ??= [.. item.Proposals])[index] = proposal with { Invoice = proposal.Invoice with { ProviderId = null } };
        }
        return revised == null ? item : item with { Proposals = revised, ReviewReason = "Het voorgestelde betaalportaal is verwijderd. Controleer de betaalgegevens." };
    }

    private Task UpdateGmailAsync(Guid generation, InvoiceMailSettings settings, string access, CancellationToken token)
    {
        var snapshot = coordinator.ReadInvoices();
        if (snapshot.Generation != generation) throw new AdministrationConflictException();
        return ApplyUpdatesAsync(generation, settings, access, PendingUpdates(snapshot.Data, settings), token);
    }

    private static IEnumerable<(InvoiceMailItem Message, bool Label)> PendingUpdates(InvoiceData data, InvoiceMailSettings settings,
        Func<InvoiceMailItem, bool>? filter = null)
    {
        var paid = data.Invoices.Where(i => i.PaidOn != null).Select(i => i.Id).ToHashSet();
        foreach (var message in data.Messages.Where(m => m.Mailbox == settings.Mailbox && m.Registered))
        {
            var label = message.PaidLabelApplied.Length == 0 && message.InvoiceIds.All(paid.Contains);
            if ((!message.ReadApplied || label) && (filter == null || filter(message))) yield return (message, label);
        }
    }

    private async Task ApplyUpdatesAsync(Guid generation, InvoiceMailSettings settings, string access,
        IEnumerable<(InvoiceMailItem Message, bool Label)> pending, CancellationToken token)
    {
        string? paidLabel = null;
        foreach (var (message, label) in pending)
        {
            var current = coordinator.ReadInvoices();
            if (current.Generation != generation) throw new AdministrationConflictException();
            if (!current.Data.Messages.Any(m => SameRegistration(m, message))) continue;
            try
            {
                // A failed label lookup or creation must not prevent Gmail from being marked read.
                if (!message.ReadApplied)
                {
                    await client.ModifyAsync(access, message.MessageId, null, markRead: true, token);
                    RecordUpdate(generation, message, m => m with { ReadApplied = true });
                }
                if (label)
                {
                    paidLabel ??= await client.PaidLabelAsync(access, settings.PaidLabel, token);
                    await client.ModifyAsync(access, message.MessageId, paidLabel, markRead: false, token);
                    RecordUpdate(generation, message, m => m with { PaidLabelApplied = settings.PaidLabel });
                }
            }
            catch (GmailRequestException ex) when (ex.Status is HttpStatusCode.NotFound or HttpStatusCode.Forbidden or HttpStatusCode.BadRequest)
            { Error = "Een Gmail-bericht kon niet bijgewerkt worden. De factuurstatus blijft lokaal bewaard (HTTP " + (int)ex.Status + ")."; }
        }
    }

    private static bool SameRegistration(InvoiceMailItem current, InvoiceMailItem message) => current.Registered &&
        current.Mailbox == message.Mailbox && current.MessageId == message.MessageId && current.InvoiceIds.SequenceEqual(message.InvoiceIds);

    private void RecordUpdate(Guid generation, InvoiceMailItem message, Func<InvoiceMailItem, InvoiceMailItem> update) => Change(generation, data =>
    {
        var index = data.Messages.FindIndex(m => SameRegistration(m, message));
        if (index < 0) return false;
        data.Messages[index] = update(data.Messages[index]);
        return true;
    });

    private Connection? LoadConnection() => HasCredentials ? JsonSerializer.Deserialize<Connection>(File.ReadAllBytes(CredentialPath), Json) : null;

    private void EnsureHomeAssistant()
    {
        if (!host.Enabled) throw new InvalidOperationException("Deze instelling is beschikbaar in de Home Assistant-app.");
    }

    private void Change(Guid generation, Func<InvoiceData, bool> change)
    {
        if (!coordinator.UpdateInvoices(generation, change)) throw new AdministrationConflictException();
    }
}

internal sealed class InvoiceGmailWorker(InvoiceGmailSync gmail) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do { await gmail.RunAsync(manual: false, stoppingToken); } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
