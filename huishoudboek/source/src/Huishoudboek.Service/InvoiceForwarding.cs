using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Huishoudboek.Core;
using MimeKit;
using MimeKit.Cryptography;
using Org.BouncyCastle.Crypto;

namespace Huishoudboek.Service;

internal sealed class InvoiceForwarding(HttpClient http)
{
    public static string OuterSender(MimeMessage message) => message.Headers.Count(h => h.Id == HeaderId.From) == 1 &&
        message.From.Count == 1 && message.From[0] is MailboxAddress address ? PayableInvoices.Address(address.Address) : "";

    public async Task<bool> TrustedAsync(MimeMessage message, string sender, InvoiceMailSettings settings, CancellationToken token)
    {
        if (sender.Length == 0 || settings.Forwarders?.Contains(sender, StringComparer.OrdinalIgnoreCase) != true ||
            message.Headers.Count(h => h.Id == HeaderId.To) != 1 ||
            !message.To.Mailboxes.Any(address => PayableInvoices.Address(address.Address) == settings.Mailbox)) return false;
        var domain = sender[(sender.LastIndexOf('@') + 1)..];
        var verifier = new DkimVerifier(new PublicKeyLocator(http)) { MinimumRsaKeyLength = 1024 };
        foreach (var signature in message.Headers.Where(h => h.Id == HeaderId.DkimSignature).Take(5))
        {
            // Authenticate the actual outer From and To and the entire forwarded message, without trusting trace headers.
            var tags = signature.Value.Split(';').Select(tag => tag.Split('=', 2, StringSplitOptions.TrimEntries)).ToArray();
            string Tag(string name) => tags.FirstOrDefault(tag => tag.Length == 2 && tag[0] == name)?[1] ?? "";
            if (!string.Equals(Tag("d"), domain, StringComparison.OrdinalIgnoreCase) || tags.Any(tag => tag[0] == "l") ||
                Tag("a") is not ("rsa-sha256" or "ed25519-sha256") ||
                !Tag("h").Split(':', StringSplitOptions.TrimEntries).Contains("to", StringComparer.OrdinalIgnoreCase)) continue;
            try { if (await verifier.VerifyAsync(message, signature, token)) return true; }
            catch (Exception ex) when (ex is FormatException or ParseException or CryptographicException or CryptoException or
                ArgumentException or IOException or NotSupportedException or HttpRequestException or JsonException ||
                ex is OperationCanceledException && !token.IsCancellationRequested) { }
        }
        return false;
    }

    public static (string Sender, string InvoiceText, int InvoiceTextStart) ForwardedBody(string body)
    {
        var marker = Regex.Match(body, @"(?im)^\s*(?:[-]+\s*)?(?:forwarded message|doorgestuurd bericht|message transféré|begin forwarded message)\b[^\r\n]*",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(150));
        if (!marker.Success) return ("", body, 0);
        var forwarded = body.AsSpan(marker.Index + marker.Length).TrimStart();
        var start = body.Length - forwarded.Length;
        var lines = forwarded.ToString().Split('\n');
        var sender = "";
        var index = 0;
        for (; index < Math.Min(lines.Length, 12); index++)
        {
            var match = Regex.Match(lines[index], @"^\s*>?\s*(From|Van|De|Date|Sent|Datum|Envoyé|Subject|Onderwerp|Objet|To|Aan|À|Cc)\s*:\s*(.*)$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(150));
            if (!match.Success)
            {
                if (string.IsNullOrWhiteSpace(lines[index]) && index + 1 < lines.Length && lines[index + 1].Contains(':')) continue;
                break;
            }
            if (match.Groups[1].Value.ToLowerInvariant() is "from" or "van" or "de") sender = PayableInvoices.Address(match.Groups[2].Value);
        }
        start = Math.Min(body.Length, start + lines.Take(index).Sum(line => line.Length + 1));
        return (sender, body[start..], start);
    }

    private sealed class PublicKeyLocator(HttpClient http) : DkimPublicKeyLocatorBase
    {
        public override AsymmetricKeyParameter LocatePublicKey(string methods, string domain, string selector, CancellationToken cancellationToken = default) =>
            LocatePublicKeyAsync(methods, domain, selector, cancellationToken).GetAwaiter().GetResult();

        public override async Task<AsymmetricKeyParameter> LocatePublicKeyAsync(string methods, string domain, string selector, CancellationToken cancellationToken = default)
        {
            if (!methods.Split(':').Contains("dns/txt") || !ValidDnsName(domain) || !ValidDnsName(selector))
                throw new FormatException("Ongeldige DKIM-sleutelverwijzing.");
            // A public DNS query contains only the signing domain and key selector.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            var name = Uri.EscapeDataString(selector + "._domainkey." + domain);
            using var response = await http.GetAsync("https://dns.google/resolve?type=TXT&name=" + name, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            await using var content = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var json = JsonDocument.Parse(await InvoiceAdministration.ReadLimitedAsync(content, 32 * 1024, timeout.Token));
            var records = json.RootElement.TryGetProperty("Answer", out var answers) ? answers.EnumerateArray()
                .Where(answer => answer.GetProperty("type").GetInt32() == 16).Select(answer => answer.GetProperty("data").GetString()).ToArray() : [];
            if (records.Length != 1 || records[0] is not { } txt) throw new FormatException("Geen unieke DKIM-sleutel gevonden.");
            return GetPublicKey(Regex.Replace(txt.Trim('"'), "\"\\s+\"", "", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(150)));
        }

        private static bool ValidDnsName(string value) => value.Length is > 0 and <= 200 &&
            value.Split('.').All(part => part.Length is > 0 and <= 63 && part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
    }
}
