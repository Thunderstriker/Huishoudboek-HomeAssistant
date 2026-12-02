using Huishoudboek.Core;

namespace Huishoudboek.Web;

public sealed class InvoiceDraft(InvoiceProposal proposal)
{
    public InvoiceProposal Proposal { get; } = proposal;
    public Guid? ProviderId { get; set; } = proposal.Invoice.ProviderId;
    public string Issuer { get; set; } = proposal.Invoice.Issuer;
    public string Number { get; set; } = proposal.Invoice.Number;
    public string Beneficiary { get; set; } = proposal.Invoice.Beneficiary;
    public string Iban { get; set; } = proposal.Invoice.Iban;
    public string Reference { get; set; } = proposal.Invoice.Reference;
    public ReceiptNumberDraft Amount { get; } = new(proposal.Invoice.Amount > 0 ? proposal.Invoice.Amount : null,
        UiCulture.Culture, minimum: 0.01m, maximum: 999_999_999m);
    public DateOnly? InvoiceDate { get; set; } = proposal.Invoice.InvoiceDate;
    public DateOnly? DueDate { get; set; } = proposal.Invoice.DueDate;

    public PayableInvoice ToInvoice() => Proposal.Invoice with { ProviderId = ProviderId, Issuer = Issuer, Number = Number,
        Beneficiary = Beneficiary, Iban = Iban, Reference = Reference, Amount = Amount.Value ?? 0, InvoiceDate = InvoiceDate, DueDate = DueDate };

    public static InvoiceDraft Empty() => new(new(new(), []));
}
