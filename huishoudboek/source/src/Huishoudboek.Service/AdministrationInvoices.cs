using Huishoudboek.Core;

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
}
