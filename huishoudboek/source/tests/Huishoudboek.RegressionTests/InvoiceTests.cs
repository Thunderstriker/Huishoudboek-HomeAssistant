using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Huishoudboek.Core;
using Huishoudboek.Infrastructure;
using Huishoudboek.Service;
using Huishoudboek.Web;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Data.Sqlite;
using MimeKit;
using MimeKit.Cryptography;

internal static partial class InvoiceTests
{
    private const string Iban = "BE68539007547034";
    private const string Reference = "+++123/4567/89002+++";
    private const string Mailbox = "bills@example.gmail.com";
    private const string GmailAddress = "invoice-fixture@gmail.com";
    private const string Forwarder = "me@example.test";
    private const string Original = "statements@example.test";
    private static readonly InvoiceProvider Portal = new(Guid.NewGuid(), "4411", "https://mijn.4411.be");

    public static IEnumerable<(string Name, Action Run)> All()
    {
        yield return ("Invoice recognition distinguishes pink slip payer, beneficiary, split cents and execution date", () =>
        {
            var result = InvoiceRecognition.Parse([
                new("Foto 1", "Factuurafzender: Demo diensten\nFactuurdatum: 01/11/2026\nVervaldatum: 22/11/2026"),
                new("Foto 2", $"""
                    Overschrijvingsopdracht
                    Rekening opdrachtgever (IBAN)     Rekening begunstigde (IBAN)
                    BE71 0961 2345 6769                BE68 5390 0754 7034
                    Naam en adres begunstigde: Demo Ontvanger
                    Bedrag: EUR CENT
                    130   79
                    Gewenste uitvoeringsdatum: 17-11-2026
                    Mededeling: {Reference}
                    """)]);
            Equal(Iban, result.Invoice.Iban); Equal("Demo Ontvanger", result.Invoice.Beneficiary);
            Equal(130.79m, result.Invoice.Amount); Equal(new DateOnly(2026, 11, 22), result.Invoice.DueDate);
            Equal(new DateOnly(2026, 11, 1), result.Invoice.InvoiceDate); Equal(Reference, result.Invoice.Reference);
            Equal("", result.Warning);
        });
        yield return ("Invoice recognition reads the 4411 statement total and transfer-slip cents without guessing between different amounts", () =>
        {
            var statement = new InvoicePage("Pagina 1", "Total statement    2.96");
            var slip = new InvoicePage("Pagina 2", "Overschrijvingsopdracht\nBedrag / Montant / Betrag     EUR     CENT\n2   ,   9   6");
            var layouts = new[]
            {
                statement,
                statement with { Text = "Total statement:\nEUR 2.96" },
                slip,
                slip with { Text = "Bedrag / Montant / Betrag\nEUR     CENT\n2 , 96" }
            };
            foreach (var layout in layouts)
            {
                var result = InvoiceRecognition.Parse([layout]);
                Equal(2.96m, result.Invoice.Amount);
                Equal("", result.Warning);
            }

            var matching = InvoiceRecognition.Parse([statement, slip]);
            Equal(2.96m, matching.Invoice.Amount);
            Equal("", matching.Warning);
            Equal(2, matching.Candidates.Count(c => c.Field == InvoiceField.Amount && c.Value == "2.96"));

            var conflicting = InvoiceRecognition.Parse([statement, slip, new("E-mailtekst", "Amount due: EUR 9.50")]);
            Equal(0m, conflicting.Invoice.Amount);
            Equal(true, conflicting.Warning.Length > 0);
        });
        yield return ("Invoice recognition keeps hospital issuer, holder and number distinct from the transfer reference", () =>
        {
            var page = new InvoicePage("Pagina 1", $"""
                UZ Voorbeeld
                Factuurnummer: F2026-123456
                Te betalen: 24,50 EUR
                Gelieve voor 19/12/2026 te storten.
                Rekening begunstigde (IBAN): {Iban}
                Op naam van: Voorbeeld Ziekenhuisgroep
                QR-code voor POM
                """);
            var result = InvoiceRecognition.Parse([page]);
            Equal("UZ Voorbeeld", InvoiceRecognition.HeaderIssuer(page)?.Value);
            Equal("Voorbeeld Ziekenhuisgroep", result.Invoice.Beneficiary); Equal("F2026-123456", result.Invoice.Number);
            Equal("", result.Invoice.Reference); Equal(24.50m, result.Invoice.Amount); Equal(new DateOnly(2026, 12, 19), result.Invoice.DueDate);
        });
        yield return ("Invoice recognition combines childcare PDF pages and ignores line items", () =>
        {
            var result = InvoiceRecognition.Parse([
                new("Pagina 1", "Factuurafzender: Gemeente Voorbeeld\nUiterste betaaldatum: 19 december 2026\nLunch 5,00\nOpvang 17,00"),
                new("Pagina 2", $"Te betalen: € 22,00\nBE68 5390 0754 7034\nKREDBEBB\nRekening van de Gemeente\n{Reference}")]);
            Equal(22m, result.Invoice.Amount); Equal(new DateOnly(2026, 12, 19), result.Invoice.DueDate); Equal(Iban, result.Invoice.Iban);
            Equal("Rekening van de Gemeente", result.Invoice.Beneficiary); Equal("Gemeente Voorbeeld", result.Invoice.Issuer);
            Equal("Pagina 1", result.Candidates.Single(c => c.Field == InvoiceField.DueDate).Source);
            Equal("Pagina 2", result.Candidates.Single(c => c.Field == InvoiceField.Iban).Source);
            Equal("", result.Warning);
        });
        yield return ("Invoice recognition reads school payment prose but never fills an empty account holder or fixes invalid details", () =>
        {
            var result = InvoiceRecognition.Parse([new("Foto", $"""
                Factuurafzender: School Voorbeeld
                Factuurdatum: 03-12-2026
                Totaal te betalen 59,00
                Gelieve dit bedrag vóór 21-12-2026 te storten op rekening BE68 5390 0754 7034 met {Reference}.
                Op naam van:
                Schooladres Voorbeeldstraat 10
                """)]);
            Equal(59m, result.Invoice.Amount); Equal(new DateOnly(2026, 12, 21), result.Invoice.DueDate); Equal("", result.Invoice.Beneficiary);
            Equal(Iban, result.Invoice.Iban); Equal(Reference, result.Invoice.Reference);
            var invalid = InvoiceRecognition.Parse([new("P1", $"Te betalen: -12,30\nIBAN: {Iban} 99\nMededeling: +++123/4567/89003+++\nGewenste uitvoeringsdatum: 21-12-2026")]);
            Equal(0m, invalid.Invoice.Amount); Equal("", invalid.Invoice.Iban); Equal("", invalid.Invoice.Reference); Equal<DateOnly?>(null, invalid.Invoice.DueDate);
            Equal(3, invalid.Candidates.Where(c => !c.Valid).Select(c => c.Field).Distinct().Count());
            Equal(false, PayableInvoices.ValidReference("+++123/4567/89002***"));
            var conflicting = InvoiceRecognition.Parse([new("P1", "Vervaldatum 21-12-2026"), new("P2", "Uiterste betaaldatum 23-12-2026")]);
            Equal<DateOnly?>(null, conflicting.Invoice.DueDate); Equal(2, conflicting.Candidates.Count);
        });
        yield return ("Invoice recognition ignores IBAN lookalikes in prose and still checks labelled and genuine IBANs", () =>
        {
            var body = new InvoicePage("E-mailtekst", $"IBAN: {Iban}");
            var pdf = new InvoicePage("factuurlink-1.pdf · pagina 3", "wanneer binnen de 30 dagen geen betwisting is ontvangen. Eventuele aanmaningskosten blijven verschuldigd.");
            var result = InvoiceRecognition.Parse([body, pdf]);
            Equal(Iban, result.Invoice.Iban);
            Equal(body.Source, result.Candidates.Single(c => c.Field == InvoiceField.Iban).Source);
            Equal("", result.Warning);
            Equal(0, InvoiceRecognition.Parse([new("PDF", "HET IBAN STAAT HIERBOVEN. WANNEER BINNEN DE 30 DAGEN GEEN BETWISTING IS ONTVANGEN.")]).Candidates.Count);

            const string germanIban = "DE89 3704 0044 0532 0130 00";
            var german = InvoiceRecognition.Parse([new("PDF", germanIban)]);
            Equal("DE89370400440532013000", german.Invoice.Iban);
            Equal("", german.Warning);
            var conflicting = InvoiceRecognition.Parse([body, new("PDF", germanIban)]);
            Equal("", conflicting.Invoice.Iban);
            Equal(true, conflicting.Warning.Length > 0);

            foreach (var malformed in new[] { $"IBAN: {Iban} 99", "IBAN begunstigde:\nDE88 3704 0044 0532 0130 00" })
            {
                var invalid = InvoiceRecognition.Parse([body, new("PDF", malformed)]);
                Equal("", invalid.Invoice.Iban);
                Equal(1, invalid.Candidates.Count(c => c.Field == InvoiceField.Iban && !c.Valid));
                Equal(true, invalid.Warning.Length > 0);
            }
        });
        yield return ("Bank confirmation requires unique reference evidence, and paid or undated invoices suppress reminders", () =>
        {
            var today = new DateOnly(2026, 12, 10);
            var bill = new PayableInvoice { Issuer = "Voorbeeld", Amount = 24, Iban = Iban, Reference = Reference, DueDate = today.AddDays(3) };
            var settings = new InvoiceReminderSettings(Enabled: true, OnDueDate: true);
            Equal(new InvoiceReminderMark(bill.Id, today.AddDays(3), false), PayableInvoices.DueReminder(bill, settings, today));
            Equal(new InvoiceReminderMark(bill.Id, today.AddDays(3), true), PayableInvoices.DueReminder(bill, settings, today.AddDays(3)));
            Equal(null, PayableInvoices.DueReminder(bill with { DueDate = null }, settings, today));
            bill = bill with { PaidOn = today };
            Equal(null, PayableInvoices.DueReminder(bill, settings, today));
            var tx = new Transaction { Amount = -24, Date = today, ImportBatchId = Guid.NewGuid(), Description = "Overschrijving" };
            var household = new HouseholdData { Transactions = [tx] };
            Equal(0, PayableInvoices.BankMatches([bill], household).Confirmed.Count);
            household.Transactions[0] = tx with { Description = $"Overschrijving {Reference}" };
            Equal(tx.Id, PayableInvoices.BankMatches([bill], household).Confirmed[bill.Id]);
            var ambiguous = PayableInvoices.BankMatches([bill, bill with { Id = Guid.NewGuid() }], household);
            Equal(0, ambiguous.Confirmed.Count); Equal(2, ambiguous.Ambiguous.Count);
            var linked = PayableInvoices.BankMatches([bill, bill with { Id = Guid.NewGuid(), BankTransactionId = tx.Id, Reference = "" }], household);
            Equal(tx.Id, linked.Confirmed.Single().Value); Equal(false, linked.Confirmed.ContainsKey(bill.Id));
        });
        yield return ("Invoice amount entry preserves cents with a comma or period and rejects extra precision", () =>
        {
            var draft = InvoiceDraft.Empty();
            draft.Amount.Text = "2,96";
            Equal(2.96m, draft.ToInvoice().Amount);
            draft.Amount.Text = "2.96";
            Equal(2.96m, draft.ToInvoice().Amount);
            draft.Amount.Text = "2,964";
            Equal(false, draft.Amount.IsValid);
            Equal(0m, draft.ToInvoice().Amount);
        });
        yield return ("Invoice menu uses the configured warning window and prioritizes unpaid invoices due today or earlier", () =>
        {
            var today = new DateOnly(2026, 12, 10);
            var data = new InvoiceData { Reminders = new(DaysBefore: 5) };
            var upcoming = new PayableInvoice { DueDate = today.AddDays(5), IsNew = true };
            Equal(default(InvoiceMenuStatus), InvoiceMenuStatus.From(data, today));
            data.Invoices.Add(upcoming);
            Equal(new InvoiceMenuStatus(true, InvoiceMenuDeadline.None), InvoiceMenuStatus.From(data, today.AddDays(-1)));
            Equal(new InvoiceMenuStatus(true, InvoiceMenuDeadline.Soon), InvoiceMenuStatus.From(data, today));
            data.Invoices.Add(new() { DueDate = today });
            Equal(new InvoiceMenuStatus(true, InvoiceMenuDeadline.Due), InvoiceMenuStatus.From(data, today));
            Equal(new InvoiceMenuStatus(true, InvoiceMenuDeadline.Due), InvoiceMenuStatus.From(data, today.AddDays(1)));
            data.Invoices[1] = data.Invoices[1] with { PaidOn = today };
            Equal(new InvoiceMenuStatus(true, InvoiceMenuDeadline.Soon), InvoiceMenuStatus.From(data, today));
            data.Invoices[0] = upcoming with { DueDate = null };
            Equal(new InvoiceMenuStatus(true, InvoiceMenuDeadline.None), InvoiceMenuStatus.From(data, today));
        });
        yield return ("Schema 26 migration and backups preserve invoice and delivery state while pausing integrations on restore", () => InDirectory(directory =>
        {
            var path = Path.Combine(directory, "source.db");
            _ = new SqliteHouseholdStore(path);
            using (var sqlite = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                sqlite.Open();
                using var command = sqlite.CreateCommand();
                command.CommandText = CategoryHierarchyTests.RemoveSchema29Column + "DROP TABLE calendar_forecast_days; DROP TABLE payable_invoices; PRAGMA user_version=26";
                command.ExecuteNonQuery();
            }
            var store = new SqliteHouseholdStore(path);
            Equal(0, store.LoadInvoices().Invoices.Count);
            Equal(1, Directory.GetFiles(directory, $"*.voor-versie-{SqliteHouseholdStore.SchemaVersion}-*.db").Length);
            var data = new InvoiceData { Mail = new(Mailbox, true), Reminders = new(true) };
            var invoice = new PayableInvoice { Issuer = "Voorbeeld", Amount = 50, DueDate = new(2026, 12, 30) };
            data.Invoices.Add(invoice);
            data.Messages.Add(new(Mailbox, "message-1", "Voorbeeld", Forwarder, Original, "", [], [invoice.Id]) { Registered = true, ReadApplied = true });
            data.Messages.Add(new(Mailbox, "message-2", "Controle", "", "", "Onbekend", [InvoiceRecognition.Parse([new("Mail", "Te betalen 8,30")])], []));
            data.ReminderMarks.Add(new(invoice.Id, invoice.DueDate.Value, false));
            store.SaveInvoices(data);
            var backup = Path.Combine(directory, "backup.db");
            store.Backup(backup);
            var target = new SqliteHouseholdStore(Path.Combine(directory, "target.db"));
            target.Restore(backup);
            var restored = target.LoadInvoices();
            Equal(invoice, restored.Invoices.Single()); Equal(false, restored.Mail.Enabled); Equal(false, restored.Reminders.Enabled);
            Equal(invoice.Id, restored.Messages[0].InvoiceIds.Single()); Equal(true, restored.Messages[0].ReadApplied);
            Equal(8.30m, restored.Messages[1].Proposals.Single().Invoice.Amount); Equal(data.ReminderMarks.Single(), restored.ReminderMarks.Single());
        }));
        yield return ("Gmail trusts a signed outer forward, reads already-read invoices, and retries message updates across restart", () =>
            InDirectory(directory => GmailScenario(directory).GetAwaiter().GetResult()));
        yield return ("Rechecking Gmail uses saved senders and removing a portal preserves invoices, senders and review items", () =>
            InDirectory(directory => GmailRecheckScenario(directory).GetAwaiter().GetResult()));
        foreach (var test in LinkedPdfTests()) yield return test;
        yield return ("Home Assistant receives generic linked reminders once across restart and skips paid invoices", () =>
            InDirectory(directory => ReminderScenario(directory).GetAwaiter().GetResult()));
    }

    private static async Task GmailScenario(string directory)
    {
        using var key = RSA.Create(2048);
        using var pem = new MemoryStream(Encoding.ASCII.GetBytes(key.ExportRSAPrivateKeyPem()));
        var signer = new DkimSigner(pem, "example.test", "fixture") { HeaderCanonicalizationAlgorithm = DkimCanonicalizationAlgorithm.Relaxed,
            BodyCanonicalizationAlgorithm = DkimCanonicalizationAlgorithm.Relaxed };
        var fixture = new GmailFixture(key.ExportSubjectPublicKeyInfo());
        fixture.Messages.Add("read", (CreateMail(signer, "A-100", Forwarder), false));
        fixture.Messages.Add("repeat", (CreateMail(signer, "A-100", Forwarder), true));
        fixture.Messages.Add("new", (CreateMail(signer, "A-101", Forwarder), true));
        fixture.MissingRawLabels = "new";
        fixture.Messages.Add("untrusted", (CreateMail(signer, "A-102", "other@example.test"), true));
        fixture.Messages.Add("spoofed", (CreateMail(null, "A-103", Forwarder), true));
        fixture.Messages.Add("general", (CreateMail(signer, "G-1", Forwarder, "unknown@example.net", $"""
            Factuurafzender: Demo School
            Totaal te betalen: 28,40 EUR
            Vervaldatum: 22/12/2026
            IBAN begunstigde: {Iban}
            Op naam van: Demo Rekeninghouder
            """), true));

        using var http = new HttpClient(fixture);
        using var recognition = new ReceiptRecognition();
        var home = new HomeAssistantOptions { Enabled = true };
        var client = new InvoiceGmailClient(http);
        var forwarding = new InvoiceForwarding(http);
        using var downloader = new InvoiceLinkDownloader(InvoiceLinkDownloader.CreateHandler());
        using (var writer = new AdministrationCoordinator(directory, initialize: true))
        {
            var gmail = new InvoiceGmailSync(writer, recognition, client, forwarding, home, downloader);
            var reminders = new InvoiceReminders(writer, home, http);
            var sessions = new WebsiteSessions(new() { Enabled = true }, new() { DataDirectory = directory, EditorToken = "test-editor", ReaderToken = "test-reader" });
            var administration = new InvoiceAdministration(writer, recognition, gmail, reminders, new TestAuth(sessions.Create(false)), sessions);
            var (generation, _) = writer.ReadInvoices();
            await administration.SaveProviderAsync(generation, Portal);
            var originalSender = new InvoiceSender(Original, "4411", Portal.Id);
            await administration.SaveSenderAsync(generation, null, originalSender with { Address = Original.ToUpperInvariant() });
            var secondSender = new InvoiceSender("other@example.test", "", null);
            await administration.SaveSenderAsync(generation, null, secondSender);
            await gmail.ConnectAsync(generation, GmailAddress, JsonSerializer.SerializeToUtf8Bytes(new InvoiceGmailCredentials("test.apps.googleusercontent.com", "secret", "token")));
            await administration.SaveMailSettingsAsync(generation, new(Enabled: true, PaidLabel: "Paid", Forwarders: [Forwarder]));
            var editedSender = secondSender with { Address = "accounts@example.test", Issuer = "Other Supplier" };
            await administration.SaveSenderAsync(generation, secondSender, editedSender);
            await administration.DeleteSenderAsync(generation, editedSender);
            var saved = (await administration.ReadAsync()).Data;
            Equal(originalSender, saved.Mail.Senders!.Single());
            Equal(Portal, saved.Providers.Single());
            Equal(Forwarder, saved.Mail.Forwarders!.Single());
            await gmail.RunAsync(true, CancellationToken.None);
            var shown = await administration.ReadAsync();
            var state = shown.Data;
            Equal(3, state.Invoices.Count); Equal(2, state.Messages.Count(m => !m.Registered));
            Equal(true, (await administration.ReadMenuAsync()).HasNew);
            Equal(3, state.Invoices.Count(i => i.IsNew));
            Equal(2, state.Messages.Count(m => m.IsNew));
            Equal(Iban, state.Invoices.Single(i => i.Issuer == "Demo School").Iban);
            Equal(state.Messages.Single(m => m.MessageId == "read").InvoiceIds.Single(), state.Messages.Single(m => m.MessageId == "repeat").InvoiceIds.Single());
            Equal(false, fixture.Modifications.Any(m => m.Id is "read" or "untrusted" or "spoofed"));
            Equal(true, fixture.Modifications.Any(m => m.Id == "new" && m.Read));
            var first = state.Invoices.Single(i => i.Number == "A-100");
            var second = state.Invoices.Single(i => i.Number == "A-101");
            Equal(Portal.Id, first.ProviderId);
            writer.UpdateInvoices(generation, current =>
            {
                var index = current.Messages.FindIndex(m => m.MessageId == "new");
                current.Messages[index].InvoiceIds.Add(first.Id);
                return true;
            });
            var pending = state.Messages.Single(m => m.MessageId == "untrusted");
            await administration.SaveAsync(generation, [pending.Proposals.Single().Invoice with { DueDate = null }], pending.Mailbox, pending.MessageId, false);
            Equal(false, fixture.Messages["untrusted"].Unread);
            Equal(true, await administration.MarkViewedAsync(shown));
            Equal(false, await administration.MarkViewedAsync(shown));
            var latest = await administration.ReadAsync();
            Equal("A-102", latest.Data.Invoices.Single(i => i.IsNew).Number);
            Equal(0, latest.Data.Messages.Count(m => m.IsNew));
            await administration.EditAsync(generation, first, first with { DueDate = null });
            Equal(false, (await administration.ReadAsync()).Data.Invoices.Single(i => i.Id == first.Id).IsNew);
            Equal(true, await administration.MarkViewedAsync(latest));
            Equal(false, (await administration.ReadMenuAsync()).HasNew);
            Equal(1, writer.ReadInvoices().Data.Mail.Forwarders!.Length);
            await reminders.MarkPaidAsync(generation, first.Id);
            fixture.FailPaid = true;
            await gmail.RunAsync(true, CancellationToken.None);
            Equal(true, gmail.Error.Length > 0);
            Equal(false, fixture.Modifications.Any(m => m.Id == "new" && m.Paid));
            await reminders.MarkPaidAsync(generation, second.Id);
        }
        fixture.FailPaid = false;
        using (var writer = new AdministrationCoordinator(directory))
        {
            var gmail = new InvoiceGmailSync(writer, recognition, client, forwarding, home, downloader);
            await gmail.RunAsync(true, CancellationToken.None);
            Equal(3, writer.ReadInvoices().Data.Messages.Count(m => m.PaidLabelApplied == "Paid"));
            Equal(0, writer.Read().Data.Transactions.Count);
            Equal(true, fixture.Modifications.Any(m => m.Id == "new" && m.Paid));
            Equal(true, fixture.Modifications.Any(m => m.Id == "untrusted" && m.Read));
            Equal(false, fixture.Modifications.Any(m => m.Id == "spoofed"));
            var count = fixture.Modifications.Count;
            await gmail.RunAsync(true, CancellationToken.None);
            Equal(count, fixture.Modifications.Count);

            var reminders = new InvoiceReminders(writer, home, http);
            var sessions = new WebsiteSessions(new() { Enabled = true }, new() { DataDirectory = directory, EditorToken = "test-editor", ReaderToken = "test-reader" });
            var administration = new InvoiceAdministration(writer, recognition, gmail, reminders, new TestAuth(sessions.Create(false)), sessions);
            var overview = await administration.ReadAsync();
            var bill = overview.Data.Invoices.Single(i => i.Number == "A-102");
            var owner = new Owner { Name = "Testgebruiker" };
            var account = new Account { Name = "Testrekening", OwnerIds = [owner.Id], OpeningDate = new(2026, 1, 1) };
            var batch = new ImportBatch { AccountId = account.Id, FileName = "synthetic.csv" };
            var payment = new Transaction { Description = "Betaling A-102", Amount = -13.40m, Date = new(2026, 12, 1), AccountId = account.Id, ImportBatchId = batch.Id };
            writer.Update(writer.Read().Revision, data =>
            {
                data.Owners.Add(owner);
                data.Accounts.Add(account);
                data.ImportBatches.Add(batch);
                data.Transactions.Add(payment);
            });
            var generation = overview.Generation;
            await administration.LinkBankPaymentAsync(generation, bill, payment.Id);
            overview = await administration.ReadAsync();
            Equal(payment.Id, overview.Bank.Confirmed[bill.Id]);
            Equal(payment.Date, overview.Data.Invoices.Single(i => i.Id == bill.Id).PaidOn);
            Equal("Paid", overview.Data.Messages.Single(m => m.MessageId == "untrusted").PaidLabelApplied);

            var first = overview.Data.Invoices.Single(i => i.Number == "A-100");
            var second = overview.Data.Invoices.Single(i => i.Number == "A-101");
            await administration.DeletePaidAsync(generation, first.Id);
            overview = await administration.ReadAsync();
            Equal(second.Id, overview.Data.Messages.Single(m => m.MessageId == "new").InvoiceIds.Single());

            count = fixture.Modifications.Count;
            await administration.DeletePaidAsync(generation, bill.Id);
            overview = await administration.ReadAsync();
            Equal(false, overview.Data.Invoices.Any(i => i.Id == bill.Id));
            Equal(payment, writer.Read().Data.Transactions.Single());
            var toReview = overview.Data.Messages.Single(m => m.MessageId == "untrusted");
            Equal(false, toReview.Registered);
            Equal(0, toReview.InvoiceIds.Count);
            Equal(count, fixture.Modifications.Count);
            var retry = toReview.Proposals.Single().Invoice;
            Equal<DateOnly?>(null, retry.PaidOn);
            Equal<Guid?>(null, retry.BankTransactionId);
            await administration.SaveAsync(generation, [retry], toReview.Mailbox, toReview.MessageId, false);
            Equal(("untrusted", false, true), fixture.Modifications.Last());
            await administration.MarkPaidAsync(generation, retry.Id);
            Equal(("untrusted", true, false), fixture.Modifications.Last());
        }
    }

    private static async Task GmailRecheckScenario(string directory)
    {
        using var key = RSA.Create(2048);
        using var pem = new MemoryStream(Encoding.ASCII.GetBytes(key.ExportRSAPrivateKeyPem()));
        var signer = new DkimSigner(pem, "example.test", "fixture");
        const string supplier = "invoices@4411.be";
        const string statement = "Afschrift nummer: 4411-100\nOpenstaand saldo: EUR 13,40\nBetaal vóór 20/12/2026";
        var fixture = new GmailFixture(key.ExportSubjectPublicKeyInfo());
        fixture.Messages.Add("forwarded", (CreateMail(signer, "4411-100", Forwarder, supplier, statement), true));
        fixture.Messages.Add("direct", (CreateMail(null, "4411-100", supplier, content: statement, forwarded: false), true));

        using var http = new HttpClient(fixture);
        using var recognition = new ReceiptRecognition();
        using var writer = new AdministrationCoordinator(directory, initialize: true);
        var home = new HomeAssistantOptions { Enabled = true };
        using var downloader = new InvoiceLinkDownloader(InvoiceLinkDownloader.CreateHandler());
        var gmail = new InvoiceGmailSync(writer, recognition, new(http), new(http), home, downloader);
        var reminders = new InvoiceReminders(writer, home, http);
        var sessions = new WebsiteSessions(new() { Enabled = true }, new() { DataDirectory = directory, EditorToken = "test-editor", ReaderToken = "test-reader" });
        var administration = new InvoiceAdministration(writer, recognition, gmail, reminders, new TestAuth(sessions.Create(false)), sessions);
        var (generation, _) = writer.ReadInvoices();
        await gmail.ConnectAsync(generation, GmailAddress, JsonSerializer.SerializeToUtf8Bytes(new InvoiceGmailCredentials("test.apps.googleusercontent.com", "secret", "token")));
        await administration.SaveMailSettingsAsync(generation, new(Enabled: true, Forwarders: [Forwarder]));
        await administration.SyncAsync();
        var initial = await administration.ReadAsync();
        Equal(0, initial.Data.Invoices.Count);
        Equal<Guid?>(null, initial.Data.Messages.Single(m => m.MessageId == "forwarded").Proposals.Single().Invoice.ProviderId);
        Equal(0, fixture.Modifications.Count);
        await administration.MarkViewedAsync(initial);

        var portal = Portal with { Name = supplier, Portal = "https://mijn.4411.be/en" };
        await administration.SaveProviderAsync(generation, portal);
        await administration.SaveSenderAsync(generation, null, new(supplier, "4411", portal.Id));
        await administration.RecheckAsync(generation, GmailAddress, "direct", CancellationToken.None);
        await administration.RecheckAsync(generation, GmailAddress, "forwarded", CancellationToken.None);
        var state = (await administration.ReadAsync()).Data;
        var direct = state.Messages.Single(m => m.MessageId == "direct");
        Equal(false, direct.Registered);
        Equal(false, direct.IsNew);
        Equal(portal.Id, direct.Proposals.Single().Invoice.ProviderId);
        Equal(true, direct.ReviewReason.Contains("doorstuuraccount"));
        var bill = state.Invoices.Single();
        Equal("4411", bill.Issuer);
        Equal(portal.Id, bill.ProviderId);
        Equal(13.40m, bill.Amount);
        Equal(new DateOnly(2026, 12, 20), bill.DueDate);
        Equal(bill.Id, state.Messages.Single(m => m.MessageId == "forwarded").InvoiceIds.Single());

        var transfer = $"{statement}\nIBAN begunstigde: {Iban}\nOp naam van: Demo Rekeninghouder\nMededeling: {Reference}";
        fixture.Messages.Add("mixed", (CreateMail(signer, "4411-100", Forwarder, supplier, transfer), true));
        await administration.SyncAsync();
        state = (await administration.ReadAsync()).Data;
        Equal(1, state.Invoices.Count);
        Equal(3, state.Messages.Count);
        var mixed = state.Messages.Single(m => m.MessageId == "mixed");
        Equal(false, mixed.Registered);
        Equal(portal.Id, mixed.Proposals.Single().Invoice.ProviderId);
        Equal(true, mixed.ReviewReason.Contains("Kies de betaalroute"));
        Equal(("forwarded", false, true), fixture.Modifications.Single());

        var updatedPortal = portal with { Portal = "https://mijn.4411.be/nl" };
        await administration.SaveProviderAsync(generation, updatedPortal, portal);
        Equal(updatedPortal, (await administration.ReadAsync()).Data.Providers.Single());
        await administration.DeleteProviderAsync(generation, updatedPortal);
        state = (await administration.ReadAsync()).Data;
        Equal(0, state.Providers.Count);
        Equal(new InvoiceSender(supplier, "4411", null), state.Mail.Senders!.Single());
        Equal(bill with { ProviderId = null }, state.Invoices.Single());
        Equal(bill.Id, state.Messages.Single(m => m.MessageId == "forwarded").InvoiceIds.Single());
        var review = state.Messages.Single(m => m.MessageId == "mixed");
        Equal<Guid?>(null, review.Proposals.Single().Invoice.ProviderId);
        Equal(Iban, review.Proposals.Single().Invoice.Iban);
        Equal(true, review.ReviewReason.Contains("betaalportaal is verwijderd"));
    }

    private static async Task ReminderScenario(string directory)
    {
        var oldToken = Environment.GetEnvironmentVariable("SUPERVISOR_TOKEN");
        Environment.SetEnvironmentVariable("SUPERVISOR_TOKEN", "fixture-token");
        try
        {
            var fixture = new SupervisorFixture();
            using var http = new HttpClient(fixture);
            var home = new HomeAssistantOptions { Enabled = true };
            var invoice = new PayableInvoice { Issuer = "Private invoice name", Amount = 13.41m, DueDate = DateOnly.FromDateTime(DateTime.Today).AddDays(3) };
            using (var writer = new AdministrationCoordinator(directory, initialize: true))
            {
                var (generation, _) = writer.ReadInvoices();
                var reminders = new InvoiceReminders(writer, home, http);
                writer.UpdateInvoices(generation, data =>
                {
                    data.Invoices.Add(invoice);
                    data.Invoices.Add(invoice with { Id = Guid.NewGuid(), PaidOn = DateOnly.FromDateTime(DateTime.Today) });
                    return true;
                });
                await reminders.TestAsync();
                await reminders.ConfigureAsync(generation, new(Enabled: true));
                await reminders.RunAsync(CancellationToken.None);
                Equal(2, fixture.Events.Count);
                Equal("/app/local_huishoudboek/facturen", fixture.Events[0].Url);
                Equal("/app/local_huishoudboek/facturen/" + invoice.Id.ToString("D"), fixture.Events[1].Url);
                Equal("Een factuur vervalt over 3 dagen. Open Huishoudboek.", fixture.Events[1].Message);
                Equal(1, writer.ReadInvoices().Data.ReminderMarks.Count);
            }
            using (var writer = new AdministrationCoordinator(directory))
            {
                await new InvoiceReminders(writer, home, http).RunAsync(CancellationToken.None);
                Equal(2, fixture.Events.Count);
            }
        }
        finally { Environment.SetEnvironmentVariable("SUPERVISOR_TOKEN", oldToken); }
    }

    private static string CreateMail(DkimSigner? signer, string number, string sender, string original = Original, string? content = null,
        bool forwarded = true, string? html = null, byte[][]? attachments = null, bool htmlOnly = false)
    {
        var statement = content ?? $"Afschrift nummer: {number}\nOpenstaand saldo: EUR 13,40\nBetaal vóór 20/12/2026";
        var body = forwarded ? $"""
            ---------- Forwarded message ---------
            From: Factuurafzender <{original}>
            Subject: Afschrift
            To: {sender}

            {statement}
            """ : statement;
        var builder = new BodyBuilder { TextBody = htmlOnly ? null : body, HtmlBody = html };
        foreach (var pdf in attachments ?? []) builder.Attachments.Add("factuur.pdf", pdf, new ContentType("application", "pdf"));
        var message = new MimeMessage { Subject = forwarded ? "Fwd: afschrift" : "Afschrift", Body = builder.ToMessageBody() };
        message.From.Add(MailboxAddress.Parse(sender)); message.To.Add(MailboxAddress.Parse(GmailAddress));
        if (signer != null) signer.Sign(message, [HeaderId.From, HeaderId.To, HeaderId.Subject]);
        else message.Headers.Add("Authentication-Results", "mx.google.com; dkim=pass header.d=example.test");
        using var stream = new MemoryStream();
        message.WriteTo(stream);
        return Convert.ToBase64String(stream.ToArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private sealed class GmailFixture(byte[] publicKey) : HttpMessageHandler
    {
        public Dictionary<string, (string Raw, bool Unread)> Messages { get; } = [];
        public List<(string Id, bool Paid, bool Read)> Modifications { get; } = [];
        public bool FailPaid { get; set; }
        public string? MissingRawLabels { get; set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "dns.google") return Reply(new { Answer = new[] { new { type = 16, data = "\"v=DKIM1; p=" + Convert.ToBase64String(publicKey) + "\"" } } });
            if (uri.Host == "oauth2.googleapis.com") return Reply(new { access_token = "fake-access", scope = InvoiceGmailClient.Scope });
            var path = uri.AbsolutePath.Split('/');
            if (path[^1] == "profile") return Reply(new { emailAddress = GmailAddress });
            if (path[^1] == "messages") return Reply(new { messages = Messages.Keys.Select(id => new { id }) });
            if (path[^1] == "labels") return Reply(new { labels = new[] { new { id = "label-paid", name = "paid", type = "user" } } });
            if (path[^1] == "modify")
            {
                using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                var paid = payload.RootElement.GetProperty("addLabelIds").EnumerateArray().Any(v => v.GetString() == "label-paid");
                var read = payload.RootElement.GetProperty("removeLabelIds").EnumerateArray().Any(v => v.GetString() == "UNREAD");
                Modifications.Add((path[^2], paid, read));
                if (paid && FailPaid) return new(HttpStatusCode.ServiceUnavailable);
                var previous = Messages[path[^2]];
                Messages[path[^2]] = (previous.Raw, previous.Unread && !read);
                var labels = new List<string> { "INBOX" };
                if (paid) labels.Add("label-paid");
                if (Messages[path[^2]].Unread) labels.Add("UNREAD");
                return Reply(new { id = path[^2], labelIds = labels });
            }
            var message = Messages[path[^1]];
            if (path[^1] == MissingRawLabels) return Reply(new { id = path[^1], raw = message.Raw });
            return Reply(new { id = path[^1], raw = message.Raw, labelIds = message.Unread ? new[] { "INBOX", "UNREAD" } : ["INBOX"] });
        }

        private static HttpResponseMessage Reply(object data) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(data)) };
    }

    private sealed class SupervisorFixture : HttpMessageHandler
    {
        public List<(string Url, string Message)> Events { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Equal("fixture-token", request.Headers.Authorization?.Parameter);
            Equal("supervisor", request.RequestUri?.Host);
            if (request.RequestUri?.AbsolutePath == "/addons/self/info")
                return new(HttpStatusCode.OK) { Content = new StringContent("{\"data\":{\"slug\":\"local_huishoudboek\"}}") };
            Equal("/core/api/events/huishoudboek_invoice_reminder", request.RequestUri?.AbsolutePath);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Equal(3, json.RootElement.EnumerateObject().Count());
            Events.Add((json.RootElement.GetProperty("url").GetString()!, json.RootElement.GetProperty("message").GetString()!));
            return new(HttpStatusCode.OK);
        }
    }

    private sealed class TestAuth(ClaimsPrincipal principal) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(principal));
    }

    private static void InDirectory(Action<string> run)
    {
        var directory = Directory.CreateTempSubdirectory("huishoudboek-invoices-");
        try { run(directory.FullName); }
        finally { directory.Delete(recursive: true); }
    }

    private static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new InvalidOperationException($"Expected {expected}, got {actual}.");
    }
}
