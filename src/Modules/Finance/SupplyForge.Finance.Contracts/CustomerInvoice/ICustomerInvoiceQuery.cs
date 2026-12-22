using SupplyForge.Finance.Contracts;

namespace SupplyForge.Finance.Contracts.CustomerInvoice;

/// <summary>
/// FIN-020/021/022 (P1B) + FIN-045: read contract over Finance's own
/// CustomerInvoice table. Branch scope applied via the DbContext global
/// query filter (BRN-010); a foreign-branch invoice is indistinguishable
/// from a missing one (BRN-012 → caller maps null to 404).
/// </summary>
public interface ICustomerInvoiceQuery
{
    /// <summary>
    /// Lists one page of invoices matching the optional filters, ordered by
    /// due date (falling back to invoice date) then creation then Id
    /// (unique tie-breaker, ADR-006 §3), with the pre-paging total
    /// (NFR-023 / PLT-076). 1-based <paramref name="page"/>, default page
    /// size 20, max 100; out-of-bounds page/pageSize throw
    /// <see cref="ArgumentOutOfRangeException"/> (the HTTP endpoint maps
    /// that to a 400 validation ProblemDetails).
    /// </summary>
    Task<PagedResult<CustomerInvoiceSummaryDto>> ListAsync(
        Guid? customerId = null,
        string? status = null,
        Guid? branchId = null,
        int page = Paging.DefaultPage,
        int pageSize = Paging.DefaultPageSize,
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
