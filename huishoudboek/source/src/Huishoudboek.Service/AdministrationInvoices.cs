using Huishoudboek.Core;
using Huishoudboek.Infrastructure;

namespace Huishoudboek.Service;

public sealed partial class AdministrationCoordinator
{
    private Guid _invoiceGeneration = Guid.NewGuid();

    internal (Guid Generation, InvoiceData Data) ReadInvoices()
    {
        lock (_gate) return (_invoiceGeneration, _store.LoadInvoices());
    }

    internal bool UpdateInvoices(Guid generation, Func<InvoiceData, bool> change)
    {
        lock (_gate)
        {
            if (generation != _invoiceGeneration) return false;
            var data = _store.LoadInvoices();
            if (change(data)) _store.SaveInvoices(data);
            return true;
        }
    }

    internal InvoiceBankEvidence InvoiceBankMatches(IReadOnlyList<PayableInvoice> invoices)
    {
        lock (_gate) return PayableInvoices.BankMatches(invoices, _data);
    }

    internal bool LinkInvoicePayment(Guid generation, PayableInvoice previous, Guid? transactionId) => UpdateInvoices(generation, data =>
    {
        var index = data.Invoices.FindIndex(i => i.Id == previous.Id);
        if (index < 0) throw new InvalidOperationException("De factuur is niet gevonden.");
        var current = data.Invoices[index];
        if (previous with { IsNew = current.IsNew } != current) throw new AdministrationConflictException();
        if (current.BankTransactionId == transactionId) return false;
        if (transactionId == null)
        {
            data.Invoices[index] = current with { BankTransactionId = null };
            return true;
        }

        var payment = _data.Transactions.FirstOrDefault(t => t.Id == transactionId && PayableInvoices.IsBankPayment(t));
        if (payment == null) throw new InvalidOperationException("Deze geïmporteerde afschrijving is niet meer beschikbaar.");
        if (data.Invoices.Any(i => i.BankTransactionId == transactionId))
            throw new InvalidOperationException("Deze bankboeking is al gekoppeld aan een andere factuur.");
        data.Invoices[index] = current with { BankTransactionId = payment.Id, PaidOn = current.PaidOn ?? payment.Date };
        return true;
    });
}
