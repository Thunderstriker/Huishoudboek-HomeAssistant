using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Huishoudboek.Core;
using Huishoudboek.Infrastructure;
using Huishoudboek.Service;
using Microsoft.Data.Sqlite;
using MimeKit.Cryptography;

internal static partial class InvoiceTests
{
    private const string DownloadHost = "www.i-active.be";
    private const string DownloadPath = "/ords/iactive_rest/pdf/afrekening_attachment";
    private const string DownloadUrl = "https://" + DownloadHost + DownloadPath;
    private const string InvoiceQuery = "?pklant=471&psubklant=&pvolgnr=8945428&pcs=fixture%7e%41%2B+%2f";
    private static readonly InvoiceSender DownloadSender = new(Original, "Gemeente Voorbeeld", null)
    {
        DownloadLinkedPdfs = true, DownloadHosts = DownloadHost, DownloadPath = DownloadPath
    };

    private static IEnumerable<(string Name, Action Run)> LinkedPdfTests()
    {
        yield return ("Invoice PDF policies normalize exact sender hosts and paths, and load and restore old and new settings", () => InDirectory(LinkedPdfSettings));
        yield return ("Invoice PDF connections pin validated public DNS addresses and reject special IPv4/IPv6 ranges", () =>
            LinkedPdfConnections().GetAwaiter().GetResult());
        yield return ("Invoice PDF downloads enforce redirect policy, strip credentials and bound response streams and cancellation", () =>
            LinkedPdfResponses().GetAwaiter().GetResult());
        yield return ("Gmail fetches linked invoice PDFs only for opted-in authenticated forwards, using current settings on recheck", () =>
            InDirectory(directory => LinkedPdfGmail(directory).GetAwaiter().GetResult()));
    }

    private static void LinkedPdfSettings(string directory)
    {
        var path = Path.Combine(directory, "policy.db");
        var store = new SqliteHouseholdStore(path);
        void WriteRaw(string json)
        {
            using var sqlite = new SqliteConnection($"Data Source={path};Pooling=False");
            sqlite.Open();
            using var command = sqlite.CreateCommand();
            command.CommandText = "INSERT OR REPLACE INTO payable_invoices (id,state) VALUES (1,$state)";
            command.Parameters.AddWithValue("$state", json);
            command.ExecuteNonQuery();
        }

        WriteRaw("""{"Mail":{"Senders":[{"Address":"statements@example.test","Issuer":"Gemeente Voorbeeld","ProviderId":null}]}}""");
        Equal(DownloadSender with { DownloadLinkedPdfs = false, DownloadHosts = "", DownloadPath = "" }, store.LoadInvoices().Mail.Senders!.Single());
        var unnormalized = DownloadSender with { DownloadHosts = " WWW.I-ACTIVE.BE.\r\n docs.example.test \nwww.i-active.be", DownloadPath = " " + DownloadPath + " " };
        var normalized = DownloadSender with { DownloadHosts = "docs.example.test\n" + DownloadHost };
        store.SaveInvoices(new() { Mail = new(Mailbox, true, Senders: [unnormalized]) });
        Equal(normalized, store.LoadInvoices().Mail.Senders!.Single());
        var backup = Path.Combine(directory, "policy-backup.db");
        store.Backup(backup);
        var restored = new SqliteHouseholdStore(Path.Combine(directory, "restored-policy.db"));
        restored.Restore(backup);
        Equal(normalized, restored.LoadInvoices().Mail.Senders!.Single());
        Equal(false, restored.LoadInvoices().Mail.Enabled);

        foreach (var invalid in new[]
        {
            DownloadSender with { DownloadHosts = "" }, DownloadSender with { DownloadHosts = "*.example.test" },
            DownloadSender with { DownloadHosts = "https://" + DownloadHost }, DownloadSender with { DownloadHosts = "127.0.0.1" },
            DownloadSender with { DownloadPath = DownloadPath + "?secret=fixture" }, DownloadSender with { DownloadPath = "/other/../pdf" }
        }) Throws<InvalidOperationException>(() => InvoiceLinkPolicy.Normalize(invalid));
        store.SaveInvoices(new() { Mail = new(Senders: [DownloadSender with { DownloadHosts = "" }]) });
        Throws<InvalidDataException>(() => store.LoadInvoices());

        bool Allowed(string link) => InvoiceLinkPolicy.TryAllowedUrl(DownloadSender, link, out _);
        Equal(true, Allowed(DownloadUrl + InvoiceQuery));
        Equal(true, Allowed("HTTPS://WWW.I-ACTIVE.BE:443" + DownloadPath));
        foreach (var invalid in new[]
        {
            "https://www.i-active.be.example.test" + DownloadPath, "https://i-active.be" + DownloadPath, "https://www.i-active.be." + DownloadPath,
            "http://" + DownloadHost + DownloadPath, "https://" + DownloadHost + ":8443" + DownloadPath, "https://" + DownloadHost + ":" + DownloadPath,
            "https://user@" + DownloadHost + DownloadPath, "https://@" + DownloadHost + DownloadPath, "https://127.0.0.1" + DownloadPath,
            "https://[::1]" + DownloadPath, "https://0177.0.0.1" + DownloadPath, DownloadUrl + "/other",
            "https://" + DownloadHost + DownloadPath.ToUpperInvariant(), DownloadUrl + "%2fother", DownloadUrl + "?a=x\r\nfoo"
        }) Equal(false, Allowed(invalid));
    }

    private static async Task LinkedPdfConnections()
    {
        var endpoint = new DnsEndPoint(DownloadHost, 443);
        var v4 = IPAddress.Parse("93.184.216.34");
        var sockets = new List<IPEndPoint>();
        ValueTask<Stream> Connect(IPEndPoint address, CancellationToken _)
        {
            sockets.Add(address);
            return ValueTask.FromResult<Stream>(new MemoryStream());
        }

        foreach (var blocked in new[]
        {
            "0.0.0.0", "10.1.2.3", "100.100.100.200", "127.1.2.3", "169.254.169.254", "172.31.0.1", "192.168.1.2", "168.63.129.16",
            "192.0.0.9", "192.0.2.1", "192.88.99.1", "198.18.1.2", "198.51.100.1", "203.0.113.1", "224.0.0.1", "240.0.0.1", "255.255.255.255",
            "::", "::1", "::ffff:127.0.0.1", "::ffff:169.254.169.254", "::ffff:192.168.1.2", "::93.184.216.34", "fe80::1%12",
            "fc00::1", "fd00:ec2::254", "fec0::1", "ff02::1", "64:ff9b::a9fe:a9fe", "100::1", "2001::1", "2001:db8::1", "2002:7f00:1::1", "3fff::1"
        })
        {
            var answer = new[] { v4, IPAddress.Parse(blocked) };
            await ThrowsAsync<HttpRequestException>(() => InvoiceLinkDownloader.ConnectPublicAsync(endpoint, (_, _) => Task.FromResult(answer), Connect, default).AsTask());
            Equal(0, sockets.Count);
        }

        var resolutions = 0;
        Task<IPAddress[]> RebindingDns(string host, CancellationToken _)
        {
            Equal(DownloadHost + ".", host);
            return Task.FromResult<IPAddress[]>(++resolutions == 1 ? [v4.MapToIPv6()] : [IPAddress.Loopback]);
        }
        await using var opened = await InvoiceLinkDownloader.ConnectPublicAsync(endpoint, RebindingDns, Connect, default);
        Equal(1, resolutions);
        Equal(new IPEndPoint(v4, 443), sockets.Single());
        await ThrowsAsync<HttpRequestException>(() => InvoiceLinkDownloader.ConnectPublicAsync(endpoint, RebindingDns, Connect, default).AsTask());
        Equal(2, resolutions);
        Equal(1, sockets.Count);

        var v6 = IPAddress.Parse("2606:4700::1111");
        await using var ipv6 = await InvoiceLinkDownloader.ConnectPublicAsync(endpoint, (_, _) => Task.FromResult(new[] { v6 }), Connect, default);
        Equal(new IPEndPoint(v6, 443), sockets.Last());
    }

    private static async Task LinkedPdfResponses()
    {
        using var sockets = InvoiceLinkDownloader.CreateHandler();
        Equal(false, sockets.AllowAutoRedirect || sockets.UseCookies || sockets.UseProxy || sockets.PreAuthenticate);
        Equal(null, sockets.Credentials);
        Equal(null, sockets.DefaultProxyCredentials);
        Equal(null, sockets.ActivityHeadersPropagator);
        Equal(null, sockets.SslOptions.RemoteCertificateValidationCallback);
        Equal(true, sockets.SslOptions.CertificateChainPolicy!.DisableCertificateDownloads);
        Equal(TimeSpan.Zero, sockets.PooledConnectionLifetime);

        var pdf = FixturePdf("T-100", "22,00");
        var uri = new Uri(DownloadUrl + InvoiceQuery);
        using var redirects = new LinkHandler((request, _) => Task.FromResult(request.RequestUri!.Query == InvoiceQuery
            ? Redirect("?second=%41%2b+", setCookie: true) : PdfResponse(pdf)));
        using var downloader = new InvoiceLinkDownloader(redirects);
        var doc = await downloader.DownloadAsync(DownloadSender, uri, "factuurlink-1.pdf", default);
        Equal(true, pdf.SequenceEqual(doc!.Content));
        Equal("factuurlink-1.pdf", doc.Name);
        Equal(2, redirects.Targets.Count);
        Equal(DownloadPath + InvoiceQuery, redirects.Targets[0].PathAndQuery);
        Equal(DownloadPath + "?second=%41%2b+", redirects.Targets[1].PathAndQuery);

        foreach (var location in new[] { "https://other.example.test" + DownloadPath, "/login", "http://" + DownloadHost + DownloadPath,
            "https://169.254.169.254" + DownloadPath, "//[::1]" + DownloadPath, "https://@" + DownloadHost + DownloadPath, DownloadUrl + InvoiceQuery })
        {
            using var handler = new LinkHandler((_, _) => Task.FromResult(Redirect(location)));
            using var restricted = new InvoiceLinkDownloader(handler);
            Equal(null, await restricted.DownloadAsync(DownloadSender, uri, "link.pdf", default));
            Equal(1, handler.Targets.Count);
        }

        var hop = 0;
        using var looping = new LinkHandler((_, _) => Task.FromResult(Redirect("?hop=" + ++hop)));
        using var capped = new InvoiceLinkDownloader(looping);
        Equal(null, await capped.DownloadAsync(DownloadSender, uri, "link.pdf", default));
        Equal(3, hop);

        var approvedSecondHost = DownloadSender with { DownloadHosts = DownloadHost + "\ndocs.example.test" };
        using var unsafeRedirect = new LinkHandler(async (request, token) =>
        {
            if (request.RequestUri!.Host == DownloadHost) return Redirect("//docs.example.test" + DownloadPath);
            await using var stream = await InvoiceLinkDownloader.ConnectPublicAsync(new(request.RequestUri.Host, 443),
                (_, _) => Task.FromResult(new[] { IPAddress.Loopback }), (_, _) => throw new InvalidOperationException("Unsafe socket attempt"), token);
            return PdfResponse(pdf);
        });
        using var privateTarget = new InvoiceLinkDownloader(unsafeRedirect);
        Equal(null, await privateTarget.DownloadAsync(approvedSecondHost, uri, "link.pdf", default));
        Equal(2, unsafeRedirect.Targets.Count);

        var oversized = new byte[PurchaseReceipts.MaximumDocumentBytes + 1];
        pdf.CopyTo(oversized, 0);
        foreach (var response in new[]
        {
            PdfResponse(oversized), ChunkedResponse(new NonSeekableBody(oversized)), ChunkedResponse(new NonSeekableBody(oversized), 100),
            ChunkedResponse(new NonSeekableBody(pdf), pdf.Length - 1), PdfResponse("not a PDF"u8.ToArray()),
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>Log in</html>", Encoding.UTF8, "text/html") },
            new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(pdf) }
        })
        {
            using var handler = new LinkHandler((_, _) => Task.FromResult(response));
            using var invalid = new InvoiceLinkDownloader(handler);
            Equal(null, await invalid.DownloadAsync(DownloadSender, uri, "link.pdf", default));
        }

        using var hanging = new LinkHandler((_, _) => Task.FromResult(ChunkedResponse(new NonSeekableBody([], stall: true))));
        using var timed = new InvoiceLinkDownloader(hanging, TimeSpan.FromMilliseconds(100));
        Equal(null, await timed.DownloadAsync(DownloadSender, uri, "link.pdf", default));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await ThrowsAsync<OperationCanceledException>(() => timed.DownloadAsync(DownloadSender, uri, "link.pdf", cancelled.Token));
    }

    private static async Task LinkedPdfGmail(string directory)
    {
        using var key = RSA.Create(2048);
        using var pem = new MemoryStream(Encoding.ASCII.GetBytes(key.ExportRSAPrivateKeyPem()));
        var signer = new DkimSigner(pem, "example.test", "fixture");
        var fixture = new GmailFixture(key.ExportSubjectPublicKeyInfo());
        var firstPdf = FixturePdf("T-100", "22,00");
        var secondPdf = FixturePdf("T-200", "18,50");
        var changedPdf = FixturePdf("T-100", "25,00");
        const string privateToken = "private-query-token";

        string Anchor(string href, string label = "periode 2026/10, retributie BKO (buitenschoolse opvang) (8945428)") =>
            $"<a title='Factuur' HREF='{WebUtility.HtmlEncode(href)}'>{label}</a>";
        string Html(string content, string original = Original, string preface = "") => $"""
            <html><body>{preface}<br>---------- Forwarded message ---------<br>
            From: Factuurafzender &lt;{original}&gt;<br>Subject: Afschrift<br>To: {Forwarder}<br>
            <div>{content}</div></body></html>
            """;

        var notice = $"Periode 2026/10, retributie BKO. Gebruik de gestructureerde mededeling op de factuur. Je hebt 30 dagen om te betalen.\nIBAN: {Iban}";
        var invoiceAnchor = Anchor(DownloadUrl + InvoiceQuery);
        fixture.Messages.Add("reenable", (CreateMail(signer, "", Forwarder, content: notice, html: Html(invoiceAnchor)), true));
        using var http = new HttpClient(fixture);
        using var links = new LinkHandler((request, _) => Task.FromResult(request.RequestUri!.Query switch
        {
            InvoiceQuery => PdfResponse(firstPdf),
            "?second" => PdfResponse(secondPdf),
            "?changed" => PdfResponse(changedPdf),
            "?broken" => PdfResponse("%PDF-1.4 unreadable"u8.ToArray()),
            "?pcs=" + privateToken => throw new HttpRequestException("Fixture download failed for " + request.RequestUri),
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>Log in</html>") }
        }));
        using var downloader = new InvoiceLinkDownloader(links);
        using var recognition = new ReceiptRecognition();
        using var writer = new AdministrationCoordinator(directory, initialize: true);
        var gmail = new InvoiceGmailSync(writer, recognition, new(http), new(http), new() { Enabled = true }, downloader);
        var (generation, _) = writer.ReadInvoices();
        var disabled = DownloadSender with { DownloadLinkedPdfs = false };
        await gmail.SaveSenderAsync(generation, null, disabled);
        await gmail.SaveSenderAsync(generation, null, DownloadSender with { Address = Forwarder });
        await gmail.ConnectAsync(generation, GmailAddress, JsonSerializer.SerializeToUtf8Bytes(new InvoiceGmailCredentials("test.apps.googleusercontent.com", "secret", "token")));
        await gmail.ConfigureAsync(generation, new(Enabled: true, Forwarders: [Forwarder]));
        await gmail.RunAsync(true, default);
        InvoiceMailItem Message(string id) => writer.ReadInvoices().Data.Messages.Single(m => m.MessageId == id);
        Equal(0, links.Targets.Count);
        Equal(false, Message("reenable").Registered);
        var initial = Message("reenable").Proposals.Single().Invoice;
        Equal(0m, initial.Amount);
        Equal<DateOnly?>(null, initial.DueDate);
        Equal("", initial.Reference);
        var printed = InvoiceRecognition.Parse([new("PDF", "Gestructureerde mededeling: 123/4567/89002")]);
        Equal(Reference, printed.Invoice.Reference);
        var invalidReference = InvoiceRecognition.Parse([new("PDF", "Gestructureerde mededeling: ***123/4567/89003***")]);
        Equal(true, invalidReference.Candidates.Any(candidate => candidate.Field == InvoiceField.Reference && !candidate.Valid));

        await gmail.SaveSenderAsync(generation, disabled, DownloadSender with { DownloadHosts = DownloadHost.ToUpperInvariant() });
        await ThrowsAsync<InvalidOperationException>(() => gmail.DeleteSenderAsync(generation, disabled));
        await gmail.RecheckAsync(generation, GmailAddress, "reenable", default);
        Equal(InvoiceQuery, links.Targets.Single().Query);
        var bill = writer.ReadInvoices().Data.Invoices.Single();
        Equal("T-100", bill.Number);
        Equal(22m, bill.Amount);
        Equal(Iban, bill.Iban);
        Equal(Reference, bill.Reference);
        Equal(new DateOnly(2026, 12, 19), bill.DueDate);
        Equal(bill.Id, Message("reenable").InvoiceIds.Single());
        Equal(false, fixture.Messages["reenable"].Unread);

        const string unknown = "unknown@example.net";
        await gmail.SaveSenderAsync(generation, null, disabled with { Address = "disabled@example.net" });
        fixture.Messages.Add("unknown", (CreateMail(signer, "", Forwarder, unknown, notice, html: Html(invoiceAnchor, unknown)), true));
        fixture.Messages.Add("disabled", (CreateMail(signer, "", Forwarder, "disabled@example.net", notice, html: Html(invoiceAnchor, "disabled@example.net")), true));
        fixture.Messages.Add("no-dkim", (CreateMail(null, "", Forwarder, content: notice, html: Html(invoiceAnchor)), true));
        fixture.Messages.Add("direct", (CreateMail(null, "", Original, content: notice, forwarded: false, html: invoiceAnchor), true));
        fixture.Messages.Add("mismatched-html", (CreateMail(signer, "", Forwarder, content: notice, html: Html(invoiceAnchor, unknown)), true));
        fixture.Messages.Add("out-of-scope", (CreateMail(signer, "", Forwarder, content: notice, html: Html("Invoice notice", preface: invoiceAnchor)), true));
        fixture.Messages.Add("different-path", (CreateMail(signer, "", Forwarder, content: notice, html: Html(Anchor(DownloadUrl + "/unsubscribe"))), true));
        await gmail.RunAsync(true, default);
        Equal(1, links.Targets.Count);
        foreach (var id in new[] { "unknown", "disabled", "no-dkim", "direct", "mismatched-html", "out-of-scope", "different-path" })
            Equal(false, Message(id).Registered);
        Equal(true, Message("mismatched-html").ReviewReason.Contains("e-maillink"));

        fixture.Messages.Add("duplicate", (CreateMail(signer, "", Forwarder, content: notice, html: Html(invoiceAnchor + invoiceAnchor), attachments: [firstPdf]), true));
        fixture.Messages.Add("attachment-and-link", (CreateMail(signer, "", Forwarder, content: notice, html: Html(Anchor(DownloadUrl + "?second")), attachments: [firstPdf]), true));
        fixture.Messages.Add("changed", (CreateMail(signer, "", Forwarder, content: notice, html: Html(Anchor(DownloadUrl + "?changed"))), true));
        fixture.Messages.Add("html-only", (CreateMail(signer, "", Forwarder, html: Html(invoiceAnchor), htmlOnly: true), true));
        var bodyInvoice = $"Factuurnummer: T-300\nTotaal te betalen: 29,00 EUR {DownloadUrl}?pcs={privateToken}\nVervaldatum: 22/12/2026\nIBAN: {Iban}\nOp naam van: Gemeente Voorbeeld";
        fixture.Messages.Add("partial", (CreateMail(signer, "", Forwarder, content: bodyInvoice,
            html: Html(Anchor(DownloadUrl + "?pcs=" + privateToken) + Anchor(DownloadUrl + "?broken")), attachments: [firstPdf]), true));
        fixture.Messages.Add("distinct-review", (CreateMail(signer, "", Forwarder, content: bodyInvoice,
            html: Html(invoiceAnchor + Anchor(DownloadUrl + "?second")), attachments: [firstPdf]), true));
        await gmail.RunAsync(true, default);
        Equal(9, links.Targets.Count);
        Equal(bill.Id, Message("duplicate").InvoiceIds.Single());
        Equal(2, Message("attachment-and-link").InvoiceIds.Count);
        Equal(bill.Id, Message("html-only").InvoiceIds.Single());
        Equal(false, Message("changed").Registered);
        Equal(25m, Message("changed").Proposals.Single().Invoice.Amount);
        var partial = Message("partial");
        Equal(false, partial.Registered);
        Equal(true, fixture.Messages["partial"].Unread);
        Equal(true, partial.ReviewReason.Contains("e-maillink"));
        Equal("T-100,T-300", string.Join(',', partial.Proposals.Select(p => p.Invoice.Number)));
        Equal(29m, partial.Proposals[1].Invoice.Amount);
        Equal(false, JsonSerializer.Serialize(partial).Contains(privateToken));
        Equal(false, Message("distinct-review").Registered);
        Equal("T-100,T-200", string.Join(',', Message("distinct-review").Proposals.Select(p => p.Invoice.Number)));

        var tooManyLinks = string.Concat(Enumerable.Range(1, 8).Select(i => Anchor(DownloadUrl + "?bad=" + i)));
        var tooManyAnchors = string.Concat(Enumerable.Repeat(Anchor("https://example.net/not-a-pdf"), 257));
        fixture.Messages.Add("attempt-limit", (CreateMail(signer, "", Forwarder, content: notice, html: Html(tooManyLinks), attachments: [firstPdf]), true));
        fixture.Messages.Add("anchor-limit", (CreateMail(signer, "", Forwarder, content: notice, html: Html(tooManyAnchors + invoiceAnchor)), true));
        fixture.Messages.Add("html-limit", (CreateMail(signer, "", Forwarder, content: notice, html: Html("<!--" + new string('x', 512 * 1024) + "-->" + invoiceAnchor)), true));
        await gmail.RunAsync(true, default);
        Equal(16, links.Targets.Count);
        foreach (var id in new[] { "attempt-limit", "anchor-limit", "html-limit" })
        {
            Equal(false, Message(id).Registered);
            Equal(true, Message(id).ReviewReason.Contains("e-maillink"));
        }
        var retainedBody = Message("attempt-limit").Proposals.Single(p => p.Invoice.DocumentHash.Length == 0).Invoice;
        Equal(Iban, retainedBody.Iban);
        Equal(0m, retainedBody.Amount);

        await gmail.DeleteSenderAsync(generation, DownloadSender);
        var remaining = writer.ReadInvoices().Data.Mail.Senders!;
        Equal(false, remaining.Any(sender => sender.Address == Original));
    }

    private static HttpResponseMessage PdfResponse(byte[] pdf)
    {
        var content = new ByteArrayContent(pdf);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Headers.TryAddWithoutValidation("Content-Disposition", "attachment; filename=../../unsafe.pdf");
        return new(HttpStatusCode.OK) { Content = content };
    }

    private static HttpResponseMessage Redirect(string target, bool setCookie = false)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.TryAddWithoutValidation("Location", target);
        if (setCookie) response.Headers.TryAddWithoutValidation("Set-Cookie", "session=fixture");
        return response;
    }

    private static HttpResponseMessage ChunkedResponse(Stream stream, long? contentLength = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        if (contentLength != null) response.Content.Headers.ContentLength = contentLength;
        response.Headers.TransferEncodingChunked = true;
        return response;
    }

    private sealed class NonSeekableBody(byte[] bytes, bool stall = false) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (stall) await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return await base.ReadAsync(buffer, token);
        }
    }

    private sealed class LinkHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public List<Uri> Targets { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Equal(HttpMethod.Get, request.Method);
            foreach (var header in new[] { "Authorization", "Proxy-Authorization", "Cookie", "Referer", "traceparent", "baggage" })
                Equal(false, request.Headers.Contains(header));
            Targets.Add(request.RequestUri!);
            return send(request, token);
        }
    }

    private static byte[] FixturePdf(string number, string amount)
    {
        var text = $"BT /F1 12 Tf 40 780 Td 20 TL (Factuurafzender: Gemeente Voorbeeld) Tj T* (Factuurnummer: {number}) Tj T* " +
            $"(Vervaldatum: 19/12/2026) Tj T* (Totaal te betalen: {amount} EUR) Tj T* (IBAN: {Iban}) Tj T* " +
            $"(Op naam van: Gemeente Voorbeeld) Tj T* (Mededeling: {Reference}) Tj ET\n";
        var objects = new[] { "<< /Type /Catalog /Pages 2 0 R >>", "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>", $"<< /Length {text.Length} >>\nstream\n{text}endstream" };
        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        foreach (var obj in objects)
        {
            offsets.Add(pdf.Length);
            pdf.Append(CultureInfo.InvariantCulture, $"{offsets.Count} 0 obj\n{obj}\nendobj\n");
        }
        var xref = pdf.Length;
        pdf.Append(CultureInfo.InvariantCulture, $"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) pdf.Append(CultureInfo.InvariantCulture, $"{offset:0000000000} 00000 n \n");
        pdf.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }

    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
