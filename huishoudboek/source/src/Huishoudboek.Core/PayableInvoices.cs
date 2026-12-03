using System.Net.Mail;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Huishoudboek.Core;

public sealed record InvoiceProvider(Guid Id, string Name, string Portal);
public sealed record InvoiceSender(string Address, string Issuer, Guid? ProviderId)
{
    public bool DownloadLinkedPdfs { get; init; }
    public string DownloadHosts { get; init; } = "";
    public string DownloadPath { get; init; } = "";
}
public sealed record InvoiceMailSettings(string Mailbox = "", bool Enabled = false, int IntervalMinutes = 15, string PaidLabel = "Betaald",
    string[]? Forwarders = null, InvoiceSender[]? Senders = null);
public sealed record InvoiceReminderSettings(bool Enabled = false, int DaysBefore = 3, bool OnDueDate = false, string PanelPath = "");

public sealed record PayableInvoice
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid? ProviderId { get; init; }
    public string Issuer { get; init; } = "";
    public string Number { get; init; } = "";
    public string Beneficiary { get; init; } = "";
    public string Iban { get; init; } = "";
    public string Reference { get; init; } = "";
    public decimal Amount { get; init; }
    public DateOnly? InvoiceDate { get; init; }
    public DateOnly? DueDate { get; init; }
    public DateOnly? PaidOn { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Guid? BankTransactionId { get; init; }
    public DateOnly RegisteredOn { get; init; }
    public string DocumentHash { get; init; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool IsNew { get; init; }
    [JsonIgnore] public string Name => Issuer.Length == 0 ? "Factuur" : Issuer;
}

public enum InvoiceField { Issuer, Number, Beneficiary, Iban, Reference, Amount, InvoiceDate, DueDate }
public sealed record InvoiceCandidate(InvoiceField Field, string Value, string Source, string Excerpt, bool Valid = true);
public sealed record InvoiceProposal(PayableInvoice Invoice, IReadOnlyList<InvoiceCandidate> Candidates, string Warning = "");

public sealed record InvoiceMailItem(string Mailbox, string MessageId, string Subject, string Forwarder, string OriginalSender,
    string ReviewReason, List<InvoiceProposal> Proposals, List<Guid> InvoiceIds)
{
    public bool Registered { get; init; }
    public bool Ignored { get; init; }
    public bool ReadApplied { get; init; }
    public string PaidLabelApplied { get; init; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool IsNew { get; init; }
    [JsonIgnore] public string Link => "https://mail.google.com/mail/u/" + Uri.EscapeDataString(Mailbox) + "/#all/" + Uri.EscapeDataString(MessageId);
}

public sealed record InvoiceReminderMark(Guid InvoiceId, DateOnly Deadline, bool OnDueDate);
public sealed record InvoiceBankEvidence(IReadOnlyDictionary<Guid, Guid> Confirmed, IReadOnlySet<Guid> Ambiguous);

public sealed class InvoiceData
{
    public List<PayableInvoice> Invoices { get; init; } = [];
    public List<InvoiceProvider> Providers { get; init; } = [];
    public List<InvoiceMailItem> Messages { get; init; } = [];
    public List<InvoiceReminderMark> ReminderMarks { get; init; } = [];
    public InvoiceMailSettings Mail { get; set; } = new();
    public InvoiceReminderSettings Reminders { get; set; } = new();
}

public static partial class PayableInvoices
{
    // Lengths from the SWIFT IBAN registry, grouped by length. A checksum does not identify the account owner.
    private static readonly Dictionary<string, int> IbanLengths = new Dictionary<int, string>
    {
        [15] = "NO", [16] = "BE", [18] = "DK FI FK FO GL NL SD", [19] = "MK SI", [20] = "AT BA EE KZ LT LU MN XK",
        [21] = "CH HR LI LV", [22] = "BG BH CR DE GB GE IE ME RS VA", [23] = "AE GI IL IQ OM SO TL",
        [24] = "AD CZ ES MD PK RO SA SE SK TN VG", [25] = "LY PT ST", [26] = "IS TR",
        [27] = "BI DJ FR GR IT MC MR SM", [28] = "AL AZ BY CY DO GT HN HU LB NI PL SV", [29] = "BR EG PS QA UA",
        [30] = "JO KW MU YE", [31] = "MT SC", [32] = "LC", [33] = "RU"
    }.SelectMany(pair => pair.Value.Split(' ').Select(country => (country, pair.Key))).ToDictionary(x => x.country, x => x.Key);

    public static int IbanLength(string country) => IbanLengths.GetValueOrDefault(country.ToUpperInvariant());
    public static string NormalizeIban(string value) => string.Concat(value.Where(c => !char.IsWhiteSpace(c))).ToUpperInvariant();

    public static bool ValidIban(string value)
    {
        var iban = NormalizeIban(value);
        if (!IbanShape().IsMatch(iban) || IbanLength(iban[..2]) != iban.Length ||
            iban.AsSpan(2, 2).SequenceEqual("00") || iban.AsSpan(2, 2).SequenceEqual("01")) return false;
        if (iban.StartsWith("BE", StringComparison.Ordinal) && iban[4..].Any(c => !char.IsAsciiDigit(c))) return false;
        var remainder = 0;
        foreach (var character in iban[4..] + iban[..4])
            remainder = char.IsAsciiDigit(character) ? (remainder * 10 + character - '0') % 97 :
                (remainder * 100 + character - 'A' + 10) % 97;
        return remainder == 1;
    }

    public static bool Structured(string value) => value.StartsWith("++", StringComparison.Ordinal) || value.EndsWith("++", StringComparison.Ordinal) ||
        value.StartsWith("***", StringComparison.Ordinal) || value.EndsWith("***", StringComparison.Ordinal);
    public static bool ValidReference(string value)
    {
        if (value.Length > 140 || value.Any(char.IsControl)) return false;
        if (!Structured(value)) return true;
        if (!StructuredShape().IsMatch(value)) return false;
        var digits = string.Concat(value.Where(char.IsAsciiDigit));
        var remainder = long.Parse(digits[..10], System.Globalization.CultureInfo.InvariantCulture) % 97;
        return (remainder == 0 ? 97 : remainder) == int.Parse(digits[10..], System.Globalization.CultureInfo.InvariantCulture);
    }

    public static string NormalizeReference(string value)
    {
        if (!Structured(value) || !ValidReference(value)) return value.Trim();
        var digits = string.Concat(value.Where(char.IsAsciiDigit));
        return $"+++{digits[..3]}/{digits[3..7]}/{digits[7..]}+++";
    }

    public static bool ValidPortal(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && uri.HostNameType == UriHostNameType.Dns && uri.Host.Contains('.') &&
        !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '\\');

    public static string Address(string value) => MailAddress.TryCreate(value.Trim(), out var address) && address.Address.Contains('@')
        ? address.Address.ToLowerInvariant() : "";

    public static PayableInvoice Confirm(InvoiceData data, PayableInvoice invoice)
    {
        var provider = data.Providers.SingleOrDefault(p => p.Id == invoice.ProviderId);
        if (invoice.ProviderId != null && provider == null) throw new InvalidOperationException("Kies een opgeslagen aanbieder.");
        var result = invoice with
        {
            Issuer = invoice.Issuer.Trim(), Number = invoice.Number.Trim(), Beneficiary = invoice.Beneficiary.Trim(),
            Iban = NormalizeIban(invoice.Iban), Reference = NormalizeReference(invoice.Reference),
            RegisteredOn = DateOnly.FromDateTime(DateTime.Today)
        };
        if (result.Issuer.Length == 0 && provider != null) result = result with { Issuer = provider.Name };
        if (result.Amount <= 0 || result.Amount > 999_999_999m || decimal.Round(result.Amount, 2) != result.Amount || result.Issuer.Length == 0)
            throw new InvalidOperationException("Vul een factuurafzender en een positief bedrag in euro in (maximaal twee decimalen).");
        if (result.Iban.Length > 0 && !ValidIban(result.Iban)) throw new InvalidOperationException("Corrigeer of wis het ongeldige IBAN.");
        if (!ValidReference(result.Reference)) throw new InvalidOperationException("Corrigeer of wis de ongeldige mededeling.");
        if (provider != null && (result.Iban.Length > 0 || result.Reference.Length > 0))
            throw new InvalidOperationException("Kies één betaalroute: het betaalportaal of een overschrijving.");
        if (result.Issuer.Length > 200 || result.Number.Length > 140 || result.Beneficiary.Length > 200 ||
            new[] { result.Issuer, result.Number, result.Beneficiary }.Any(v => v.Any(char.IsControl)))
            throw new InvalidOperationException("Gebruik korte factuurvelden zonder regeleinden.");
        return result;
    }

    public static bool SameIdentity(PayableInvoice first, PayableInvoice second) =>
        first.DocumentHash.Length > 0 && first.DocumentHash == second.DocumentHash ||
        first.Number.Length > 0 && string.Equals(first.Number, second.Number, StringComparison.OrdinalIgnoreCase) &&
        (first.ProviderId != null && first.ProviderId == second.ProviderId ||
         first.Issuer.Length > 0 && string.Equals(first.Issuer, second.Issuer, StringComparison.OrdinalIgnoreCase));

    public static bool SamePayment(PayableInvoice first, PayableInvoice second) => first.Amount == second.Amount &&
        first.DueDate == second.DueDate && first.ProviderId == second.ProviderId && first.Iban == second.Iban && first.Reference == second.Reference &&
        (first.Beneficiary.Length == 0 || second.Beneficiary.Length == 0 || string.Equals(first.Beneficiary, second.Beneficiary, StringComparison.OrdinalIgnoreCase));

    public static bool IsBankPayment(Transaction transaction) =>
        transaction.ImportBatchId != null && transaction.Kind == TransactionKind.Normal && transaction.Amount < 0;

    public static InvoiceBankEvidence BankMatches(IEnumerable<PayableInvoice> invoices, HouseholdData household)
    {
        var bills = invoices.ToArray();
        var bankPayments = household.Transactions.Where(IsBankPayment).ToDictionary(tx => tx.Id);
        var linked = bills.Where(i => i.BankTransactionId is { } id && bankPayments.ContainsKey(id))
            .ToDictionary(i => i.Id, i => i.BankTransactionId!.Value);
        var reserved = linked.Values.ToHashSet();
        var debits = bankPayments.Values.Where(tx => !reserved.Contains(tx.Id)).ToLookup(tx => -tx.Amount);
        var matches = (from invoice in bills
                       where invoice.PaidOn != null && invoice.BankTransactionId == null && invoice.Reference.Length > 0 && invoice.Iban.Length > 0
                       let paidOn = invoice.PaidOn.GetValueOrDefault()
                       let reference = BankReferences.Normalize(invoice.Reference)
                       where reference.Length >= 6
                       from tx in debits[invoice.Amount]
                       where tx.Date.DayNumber >= (invoice.InvoiceDate ?? paidOn).DayNumber - 7 && tx.Date.DayNumber <= paidOn.DayNumber + 14
                       where ContainsBankIdentifier(tx.Description, reference) && (Structured(invoice.Reference) || ContainsBankIdentifier(tx.Description, invoice.Iban))
                       select (Invoice: invoice.Id, Transaction: tx.Id)).ToArray();
        var uniqueTransactions = matches.GroupBy(m => m.Transaction).Where(g => g.Count() == 1).Select(g => g.Key).ToHashSet();
        foreach (var group in matches.GroupBy(m => m.Invoice).Where(g => g.Count() == 1 && uniqueTransactions.Contains(g.First().Transaction)))
            linked.Add(group.Key, group.First().Transaction);
        return new(linked, matches.Select(m => m.Invoice).Where(id => !linked.ContainsKey(id)).ToHashSet());
    }

    private static bool ContainsBankIdentifier(string description, string identifier)
    {
        var separator = @"[ /.*+\-]*";
        var identifierPattern = string.Join(separator, identifier.Select(c => Regex.Escape(c.ToString())));
        var boundary = identifier.All(char.IsAsciiDigit) ? @"[0-9]" : @"[\p{L}0-9]";
        return Regex.IsMatch(description, $"(?<!{boundary}){identifierPattern}(?!{boundary})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(150));
    }

    public static InvoiceReminderMark? DueReminder(PayableInvoice invoice, InvoiceReminderSettings settings, DateOnly today)
    {
        if (!settings.Enabled || invoice.PaidOn != null || invoice.DueDate is not { } deadline) return null;
        var days = deadline.DayNumber - today.DayNumber;
        if (days == 0 && settings.OnDueDate) return new(invoice.Id, deadline, true);
        return days > 0 && days <= settings.DaysBefore ? new(invoice.Id, deadline, false) : null;
    }

    [GeneratedRegex("^[A-Z]{2}[0-9]{2}[A-Z0-9]{11,30}$", RegexOptions.CultureInvariant)]
    private static partial Regex IbanShape();
    [GeneratedRegex(@"^(?<wrap>\+\+\+|\*\*\*)\s*(?:[0-9]{12}|[0-9]{3}\s*/\s*[0-9]{4}\s*/\s*[0-9]{5})\s*\k<wrap>$", RegexOptions.CultureInvariant)]
    private static partial Regex StructuredShape();
}
