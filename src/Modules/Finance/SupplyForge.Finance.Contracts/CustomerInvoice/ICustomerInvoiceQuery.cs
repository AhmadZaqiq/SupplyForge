namespace SupplyForge.Finance.Contracts.CustomerInvoice;

/// <summary>
/// FIN-020/021/022 (P1B) + FIN-045: read contract over Finance's own
/// CustomerInvoice table. Branch scope applied via the DbContext global
/// query filter (BRN-010); a foreign-branch invoice is indistinguishable
/// from a missing one (BRN-012 → caller maps null to 404).
/// </summary>
public interface ICustomerInvoiceQuery
{
    /// <summary>Lists invoices matching the optional filters, oldest due first.</summary>
    Task<IReadOnlyList<CustomerInvoiceSummaryDto>> ListAsync(
        Guid? customerId = null,
        string? status = null,
        Guid? branchId = null,
        CancellationToken cancellationToken = default);

    /// <summary>Returns one invoice with lines and coverage totals, or null when not visible.</summary>
    Task<CustomerInvoiceDetailDto?> GetAsync(Guid invoiceId, CancellationToken cancellationToken = default);
}

/// <summary>Summary view of a CustomerInvoice row. Primitives only (leaf assembly).</summary>
public sealed record CustomerInvoiceSummaryDto(
    Guid Id,
    string InvoiceNumber,
    Guid DispatchId,
    Guid SalesOrderId,
    Guid BranchId,
    Guid CustomerId,
    DateTimeOffset InvoiceDate,
    DateTimeOffset? DueDate,
    decimal Subtotal,
    decimal TaxAmount,
    decimal ShippingAmount,
    decimal TotalAmount,
    string Status,
    bool IsOverdue);

/// <summary>One frozen invoice line (FIN-021).</summary>
public sealed record CustomerInvoiceLineDto(
    Guid Id,
    Guid SalesOrderLineId,
    Guid ProductId,
    decimal Qty,
    decimal UnitPrice,
    decimal Discount,
    decimal TaxRate,
    decimal NetAmount,
    decimal TaxAmount,
    decimal LineTotal);

/// <summary>Detail view: summary fields plus lines and coverage (FIN-CALC-14).</summary>
public sealed record CustomerInvoiceDetailDto(
    CustomerInvoiceSummaryDto Invoice,
    IReadOnlyList<CustomerInvoiceLineDto> Lines,
    decimal AllocatedTotal,
    decimal AppliedCreditNotesTotal,
    decimal OpenBalance);
