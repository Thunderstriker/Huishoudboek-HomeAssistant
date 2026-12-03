using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Huishoudboek.Core;

public sealed record InvoicePage(string Source, string Text);

public static class InvoiceRecognition
{
    private const string AmountLabel = @"(?:totaal\s+(?:te betalen|verschuldigd)|te betalen(?:\s+bedrag)?|bedrag\s+te betalen|openstaand(?:e)?\s+(?:saldo|bedrag)|nog te betalen|verschuldigd(?:e bedrag)?|montant (?:total )?(?:à payer|dû)|solde (?:à payer|dû)|(?:total |outstanding )?amount due|outstanding (?:balance|amount)|total\s+statement|bedrag\s*/\s*montant\s*/\s*betrag|bedrag(?=\s*(?:[:：]|\(?EUR\)?\s*(?:CENT|CTS))))";
    private const string DueLabel = @"(?:uiterste\s+(?:betaal|betalings)datum|vervaldatum|vervalt\s+op|(?:betaal|betalings)deadline|te betalen\s+(?:tegen|vóór|voor|uiterlijk)|betaal(?:baar)?\s+(?:tegen|vóór|voor|uiterlijk)|betaal(?:datum|termijn)\s*[:：]|(?:datum limite de paiement|date d['’]échéance|à payer avant|échéance)|(?:payment )?due date|due (?:on|by)|pay by)";
    private const string DateLabel = @"(?:factuurdatum|datum (?:van de )?factuur|afschriftdatum|date de (?:la )?facture|(?:invoice|statement) date)";
    private const string Execution = @"(?:gewenste uitvoeringsdatum|uitvoeringsdatum|date d['’]exécution|execution date)";
    private const string EuroCentsHeader = @"^(?:bedrag\s*[:：]?\s*)?\(?EUR\)?\s*(?:[|/]\s*)?(?:CENT(?:EN|S)?|CTS?)\b";
    private const string SplitAmount = @"^([-−]?[0-9]{1,9})(?:\s*[,.|]\s*|\s+[| ]*)([0-9][ \t]*[0-9])(?:\s|$)";
    private const string BeneficiaryLabel = @"(?:naam en adres (?:van de )?begunstigde|naam begunstigde|naam rekeninghouder|op naam van|rekeninghouder|bénéficiaire|begunstigde)";
    private const string Payer = @"(?:opdrachtgever|betaler|debiteur|payer|donneur d['’]ordre)";
    private const string IssuerLabel = @"(?:factuurafzender|factuur van|afzender|afz\.(?=\s)|leverancier|uitgereikt door|fournisseur|émis par|issued by)";
    private const string NumberLabel = @"(?:factuur\s*(?:nummer|nr\.?|n[°º]|#)|afschrift\s*(?:nummer|nr\.?|#)|(?:n[°ºo]|numéro)\s*(?:de\s+)?facture|(?:invoice|statement)\s*(?:number|no\.?|#))";
    private const string StructuredRefLabel = @"(?:gestructureerde\s+(?:mededeling|betalingsreferentie|overschrijvingsreferentie)|communication structurée|structured payment reference)";
    private const string RefLabel = $@"(?:{StructuredRefLabel}|(?:vrije\s+)?mededeling|(?:betalings|overschrijvings)referentie|communication|référence (?:de paiement|du paiement)|payment reference)";
    private const string Date = @"(?:\d{4}[-/.]\d{1,2}[-/.]\d{1,2}|\d{1,2}[-/.]\d{1,2}[-/.](?:\d{4}|\d{2})|\d{1,2}\s+[\p{L}.]+\s+\d{4})";
    private const string Money = @"(?<![\d.,])[-−]?(?:\d{1,3}(?:[.\u00a0\u202f ]\d{3})+|\d+)(?:[,.]\d{2})?(?![\d.,])";
    private const string Structured = @"(?:\+{2,}|\*{3})\s*[0-9 /\t]{8,24}\s*(?:\+{2,}|\*{3})";
    private const string IbanStart = @"(?<![A-Z0-9])[A-Z]{2}[ \t]*[0-9]{2}(?=[ \t]*[A-Z0-9])";
    private const string IbanLabel = @"\b(?:IBAN(?:[ \t]+(?:begunstigde|bénéficiaire|beneficiary))?|rekening(?:nummer)?[ \t]+begunstigde)\b[ \t():：-]*$";
    private const string Bic = @"(?:\b(?:BIC|SWIFT)\b\s*[:：]?\s*)?\b[A-Z]{6}[A-Z0-9]{2}(?:[A-Z0-9]{3})?\b";
    private static readonly ConcurrentDictionary<string, Regex> Patterns = new();
    private static readonly Regex Labels = Pattern($@"(?<![\p{{L}}])(?:{DueLabel}|{AmountLabel}|{DateLabel}|{Execution}|{NumberLabel}|{RefLabel}|{IssuerLabel}|{BeneficiaryLabel}|{Payer}|\bIBAN\b|\bBIC\b)(?![\p{{L}}])");
    private static readonly CultureInfo[] Cultures = [CultureInfo.GetCultureInfo("nl-BE"), CultureInfo.GetCultureInfo("fr-BE"), CultureInfo.GetCultureInfo("en-GB")];

    public static InvoiceProposal Parse(IEnumerable<InvoicePage> pages, string documentHash = "")
    {
        var candidates = new List<InvoiceCandidate>();
        foreach (var page in pages) ReadPage(page, candidates);
        string Value(InvoiceField field)
        {
            var found = candidates.Where(c => c.Field == field).ToArray();
            var values = found.Select(c => c.Value).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
            return values.Length == 1 && found.All(c => c.Valid) ? values[0] : "";
        }
        DateOnly? Day(InvoiceField field) => DateOnly.TryParseExact(Value(field), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;
        var amount = decimal.TryParse(Value(InvoiceField.Amount), CultureInfo.InvariantCulture, out var euros) ? euros : 0;
        var invoice = new PayableInvoice { Issuer = Value(InvoiceField.Issuer), Number = Value(InvoiceField.Number),
            Beneficiary = Value(InvoiceField.Beneficiary), Iban = Value(InvoiceField.Iban), Reference = Value(InvoiceField.Reference),
            Amount = amount, InvoiceDate = Day(InvoiceField.InvoiceDate), DueDate = Day(InvoiceField.DueDate), DocumentHash = documentHash };
        var warning = candidates.Any(c => !c.Valid) || candidates.GroupBy(c => c.Field)
            .Any(g => g.Select(c => c.Value).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any())
            ? "Er zijn ongeldige of tegenstrijdige voorstellen. Controleer de bron." : "";
        return new(invoice, candidates, warning);
    }

    private static void ReadPage(InvoicePage page, List<InvoiceCandidate> candidates)
    {
        var lines = page.Text.Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Take(1500).ToArray();
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            var next = lines.ElementAtOrDefault(index + 1) ?? "";
            var third = lines.ElementAtOrDefault(index + 2) ?? "";
            void Add(InvoiceField field, string value, string excerpt, bool valid = true)
            {
                value = Clean(value, 200);
                if (value.Length == 0) return;
                var suggestion = new InvoiceCandidate(field, value, page.Source, Clean(excerpt, 320), valid);
                if (candidates.Count < 150 && !candidates.Contains(suggestion)) candidates.Add(suggestion);
            }

            foreach (var (_, segment) in Segments(line, AmountLabel))
            {
                var portion = segment.Trim().Trim(':', '：').Trim();
                var here = IsMatch(portion, EuroCentsHeader);
                var split = here || IsMatch(next, EuroCentsHeader);
                var row = split ? (here ? next : third) : portion;
                var pair = split ? Match(row, SplitAmount) : System.Text.RegularExpressions.Match.Empty;
                if (pair.Success) AddAmount(pair.Groups[1].Value + "," + pair.Groups[2].Value, line + " · " + row, Add);
                else
                {
                    if (portion.Length == 0 && !Labels.IsMatch(next)) portion = next;
                    if (IsMatch(portion, @"\b(?:USD|CHF|GBP|CAD|JPY|AUD)\b|[$£]")) continue;
                    var noDates = Pattern(Date).Replace(portion, " ");
                    foreach (Match value in Matches(noDates, Money))
                        if (value.Value.Contains(',') || value.Value.Contains('.') || IsMatch(noDates, @"^\s*(?:[-−]?\d+)[.;]?\s*$") ||
                            IsMatch(noDates[..value.Index], @"(?:\bEUR|€)\s*$") || IsMatch(noDates[(value.Index + value.Length)..], @"^\s*(?:EUR\b|€)"))
                        {
                            var negative = IsMatch(noDates[..value.Index], @"\(\s*(?:EUR\s*|€\s*)?$") &&
                                IsMatch(noDates[(value.Index + value.Length)..], @"^\s*(?:EUR\s*|€\s*)?\)");
                            AddAmount(negative ? "-" + value.Value.TrimStart('-', '−') : value.Value, line + " · " + portion, Add);
                        }
                }
            }
            if (IsMatch(line, EuroCentsHeader) && IsMatch(lines.ElementAtOrDefault(index - 1) ?? "", @"bedrag|overschrijvingsopdracht|montant"))
            {
                var pair = Match(next, SplitAmount);
                if (pair.Success) AddAmount(pair.Groups[1].Value + "," + pair.Groups[2].Value, line + " · " + next, Add);
            }

            foreach (var label in new[] { (DueLabel, InvoiceField.DueDate), (DateLabel, InvoiceField.InvoiceDate) })
                foreach (var (_, segment) in Segments(line, label.Item1))
                {
                    var plain = segment.Trim(' ', ':', '：', '-', '*');
                    var nearby = plain.Length == 0 && !Labels.IsMatch(next) ? next : plain;
                    var date = Match(nearby, @"^\s*" + Date + @"(?!\d)");
                    if (date.Success) AddDate(label.Item2, date.Value.Trim(), line + " · " + nearby, Add);
                }
            if (!IsMatch(line, Execution))
                foreach (Match deadline in Matches(line, $@"\b(?:voor|vóór|uiterlijk|avant)\s+({Date})\s+(?:te\s+)?(?:storten|betalen|overschrijven|verser)\b"))
                    AddDate(InvoiceField.DueDate, deadline.Groups[1].Value, line, Add);

            foreach (var (_, value) in Segments(line, IssuerLabel))
            {
                var name = FieldText(value, next);
                if (IsMatch(line, @"\bAfz\.\s")) name = name.Split(" - ", 2)[0];
                Add(InvoiceField.Issuer, name, line + " · " + name);
            }
            foreach (var (_, value) in Segments(line, NumberLabel))
            {
                var number = Match(FieldText(value, next), @"^[\p{L}0-9][\p{L}0-9./_-]{0,80}").Value.TrimEnd('.', '/');
                if (number.Any(char.IsAsciiDigit)) Add(InvoiceField.Number, number, line + " · " + FieldText(value, next));
            }
            foreach (var (_, value) in Segments(line, BeneficiaryLabel))
            {
                // Never promote the next unlabeled line after an empty “Op naam van”.
                var name = value.Split('|', 2)[0].Trim(' ', ':', '：', '-', '*');
                if (LooksLikeName(name)) Add(InvoiceField.Beneficiary, name, line);
                if (name.Length == 0 && !IsMatch(line, @"op naam van") && LooksLikeName(next) && !Labels.IsMatch(next))
                    Add(InvoiceField.Beneficiary, next, line + " · " + next);
            }
            foreach (Match reference in Matches(line, Structured))
            {
                var valid = PayableInvoices.ValidReference(reference.Value);
                Add(InvoiceField.Reference, PayableInvoices.NormalizeReference(reference.Value), line, valid);
            }
            foreach (var (label, value) in Segments(line, RefLabel))
            {
                var reference = value.Trim(' ', ':', '：', '-');
                if (reference.Length == 0 && !Labels.IsMatch(next)) reference = next;
                reference = reference.TrimEnd('.');
                var structured = Match(reference, Structured);
                if (structured.Success) reference = structured.Value;
                else if (IsMatch(label, StructuredRefLabel) && !PayableInvoices.Structured(reference))
                {
                    // A reminder to use the structured reference printed on the invoice is not a payment reference.
                    if (!IsMatch(reference, @"^[0-9][0-9 \t/]*$")) continue;
                    reference = "+++" + reference + "+++";
                }
                if (reference.Length > 0) Add(InvoiceField.Reference, PayableInvoices.NormalizeReference(reference), line + " · " + reference,
                    PayableInvoices.ValidReference(reference));
            }

            var previous = lines.ElementAtOrDefault(index - 1) ?? "";
            var previousIbanLabel = IsMatch(previous, IbanLabel);
            var ibanStarts = Matches(line, IbanStart).Cast<Match>().Where(m => PayableInvoices.IbanLength(m.Value[..2]) > 0 ||
                IsMatch(line[..m.Index], IbanLabel) || m.Index == 0 && previousIbanLabel).ToArray();
            var previousPayer = Match(previous, Payer);
            var previousBeneficiary = Match(previous, BeneficiaryLabel);
            var twoIbanColumns = previousPayer.Success && previousBeneficiary.Success && ibanStarts.Length == 2;
            foreach (var start in ibanStarts)
            {
                var before = line[..start.Index];
                var payer = Matches(before, Payer).Cast<Match>().LastOrDefault();
                var beneficiary = Matches(before, BeneficiaryLabel).Cast<Match>().LastOrDefault();
                if (payer is not null && (beneficiary is null || payer.Index > beneficiary.Index) ||
                    before.Trim().Length == 0 && previousPayer.Success && !previousBeneficiary.Success) continue;
                if (payer == null && beneficiary == null && twoIbanColumns &&
                    start == ibanStarts[previousPayer.Index < previousBeneficiary.Index ? 0 : 1]) continue;
                var length = PayableInvoices.IbanLength(start.Value[..2]);
                var remainder = line[start.Index..];
                var value = ReadIban(remainder, length > 0 ? length : 34, out var tail);
                var valid = PayableInvoices.ValidIban(value);
                // In running text a country code and check digits can simply be words and a number (e.g. "de 30 dagen").
                var labelled = IsMatch(before, IbanLabel) || previousIbanLabel && (start.Index == 0 || twoIbanColumns);
                if (!valid && !labelled) continue;
                Add(InvoiceField.Iban, value, line, valid);
                if (!valid) continue;
                var bicHere = IsMatch(tail.Trim(' ', '|', ':'), "^" + Bic + "$");
                var bicNext = IsMatch(next, "^" + Bic + "$") && (next == next.ToUpperInvariant() || IsMatch(next, @"^(BIC|SWIFT)\b"));
                var afterBic = bicHere ? next : bicNext ? third : "";
                if (LooksLikeName(afterBic) && !Labels.IsMatch(afterBic) && !IsMatch(afterBic, Structured))
                    Add(InvoiceField.Beneficiary, afterBic, line + " · " + afterBic);
            }
        }

    }

    public static InvoiceCandidate? HeaderIssuer(InvoicePage page)
    {
        var header = page.Text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        return LooksLikeName(header) && !Labels.IsMatch(header) &&
            !IsMatch(header, @"\b(?:factuur|invoice|facture|afschrift|overschrijvingsopdracht|overschrijving|forwarded|doorgestuurd)\b|[@€]")
            ? new(InvoiceField.Issuer, Clean(header, 200), page.Source, Clean(header, 320)) : null;
    }

    private static string ReadIban(string value, int length, out string tail)
    {
        var pieces = Matches(value, @"^[A-Z]{2}|\G[ \t]*[A-Z0-9]+").Cast<Match>();
        var text = "";
        var end = 0;
        foreach (var piece in pieces)
        {
            var token = piece.Value.Trim();
            if (text.Length >= length)
            {
                // A separated group of extra digits is still part of the printed value; never accept its valid prefix.
                if (text.Length == length && token.All(char.IsAsciiDigit) && piece.Value.Length - token.Length <= 1)
                {
                    text += token;
                    end = piece.Index + piece.Length;
                }
                break;
            }
            text += token;
            end = piece.Index + piece.Length;
        }
        tail = value[end..];
        return text;
    }

    private static IEnumerable<(string Label, string Value)> Segments(string line, string label)
    {
        foreach (Match match in Matches(line, $@"(?<![\p{{L}}]){label}(?![\p{{L}}])"))
        {
            var suffix = line[(match.Index + match.Length)..];
            var boundary = Labels.Match(suffix);
            yield return (match.Value, boundary.Success ? suffix[..boundary.Index] : suffix);
        }
    }

    private static string FieldText(string value, string next)
    {
        var clean = value.Trim(' ', ':', '：', '-', '*');
        return clean.Length == 0 && !Labels.IsMatch(next) ? next : clean;
    }

    private static bool LooksLikeName(string name) => name.Length is >= 3 and <= 160 && name.Count(char.IsLetter) >= 3 &&
        name.Count(char.IsLetter) > name.Count(char.IsDigit) && !name.Any(c => c is '@' or ':' or '+' or '€');

    private static void AddAmount(string text, string excerpt, Action<InvoiceField, string, string, bool> add)
    {
        var value = string.Concat(text.Where(c => !char.IsWhiteSpace(c))).Replace('−', '-');
        if (value.Contains(',')) value = value.Replace(".", "").Replace(',', '.');
        else if (value.Length - value.LastIndexOf('.') - 1 != 2) value = value.Replace(".", "");
        if (decimal.TryParse(value, CultureInfo.InvariantCulture, out var amount))
            add(InvoiceField.Amount, amount.ToString("0.00", CultureInfo.InvariantCulture), excerpt, amount is > 0 and <= 999_999_999m);
    }

    private static void AddDate(InvoiceField field, string text, string excerpt, Action<InvoiceField, string, string, bool> add)
    {
        var normalized = text.Replace('.', '-').Replace('/', '-');
        foreach (var culture in Cultures)
            if (DateOnly.TryParseExact(normalized, ["d-M-yyyy", "yyyy-M-d", "d-M-yy", "d MMMM yyyy", "d MMM yyyy"], culture, DateTimeStyles.AllowWhiteSpaces, out var date))
            {
                add(field, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), excerpt, true);
                return;
            }
        add(field, text, excerpt, false);
    }

    private static string Clean(string value, int limit) => new(value.Trim().Where(c => !char.IsControl(c)).Take(limit).ToArray());
    private static Regex Pattern(string pattern) => Patterns.GetOrAdd(pattern,
        static value => new Regex(value, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(150)));
    private static Match Match(string text, string pattern) => Pattern(pattern).Match(text);
    private static MatchCollection Matches(string text, string pattern) => Pattern(pattern).Matches(text);
    private static bool IsMatch(string text, string pattern) => Pattern(pattern).IsMatch(text);
}
