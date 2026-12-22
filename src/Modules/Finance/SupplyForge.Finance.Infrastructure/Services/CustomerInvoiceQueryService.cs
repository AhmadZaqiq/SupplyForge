using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Contracts.CustomerInvoice;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Finance.Contracts;

namespace SupplyForge.Finance.Infrastructure.Services;

/// <summary>
/// FIN-020/021/022 read side: queries Finance's own CustomerInvoice table
/// (MOD-1). Branch scope comes from the DbContext global query filter
/// (BRN-010) — foreign-branch rows are invisible here and the HTTP layer
/// maps that to 404 (BRN-012). Overdue is derived (FIN-022), coverage
/// totals follow FIN-CALC-14 (allocations minus reversed payments are
/// already excluded by the allocation service; applied credit notes only).
/// </summary>
public sealed class CustomerInvoiceQueryService : ICustomerInvoiceQuery
{
    private readonly FinanceDbContext _db;

    public CustomerInvoiceQueryService(FinanceDbContext db)
    {
        _db = db;
    }

    public async Task<PagedResult<CustomerInvoiceSummaryDto>> ListAsync(
        Guid? customerId = null,
        string? status = null,
        Guid? branchId = null,
        int page = Paging.DefaultPage,
        int pageSize = Paging.DefaultPageSize,
        CancellationToken cancellationToken = default)
    {
        if (!Paging.IsValid(page, pageSize))
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize),
                $"page must be >= {Paging.DefaultPage} and 1 <= pageSize <= {Paging.MaxPageSize}.");
        }

        var query = _db.CustomerInvoices.AsNoTracking();

        if (customerId is { } cid)
        {
            query = query.Where(i => i.CustomerId == cid);
        }

        if (branchId is { } bid)
        {
            query = query.Where(i => i.BranchId == bid);
        }

        if (!string.IsNullOrWhiteSpace(status)
            && Enum.TryParse<CustomerInvoiceStatus>(status, ignoreCase: true, out var parsed))
        {
            query = query.Where(i => i.Status == parsed);
        }

        var now = DateTimeOffset.UtcNow;
        var total = await query.CountAsync(cancellationToken);
        var rows = await query
            .OrderBy(i => i.DueDate ?? i.InvoiceDate)
            .ThenBy(i => i.CreatedAt)
            .ThenBy(i => i.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return new PagedResult<CustomerInvoiceSummaryDto>(
            rows.Select(i => ToSummary(i, now)).ToList(), total, page, pageSize);
    }

    public async Task<CustomerInvoiceDetailDto?> GetAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        var invoice = await _db.CustomerInvoices
            .AsNoTracking()
            .Include(i => i.Lines)
            .FirstOrDefaultAsync(i => i.Id == invoiceId, cancellationToken);

        if (invoice is null)
        {
            return null;
        }

        var allocatedTotal = await _db.CustomerPaymentAllocations
            .AsNoTracking()
            .Where(a => a.CustomerInvoiceId == invoiceId)
            .SumAsync(a => (decimal?)a.Amount, cancellationToken) ?? 0m;

        var creditNotesTotal = await _db.CustomerCreditNotes
            .AsNoTracking()
            .Where(n => n.CustomerInvoiceId == invoiceId && n.Status == CustomerCreditNoteStatus.Applied)
            .SumAsync(n => (decimal?)n.Amount, cancellationToken) ?? 0m;

        var lines = invoice.Lines
            .OrderBy(l => l.Id)
            .Select(l => new CustomerInvoiceLineDto(
                l.Id, l.SalesOrderLineId, l.ProductId, l.Qty, l.UnitPrice,
                l.Discount, l.TaxRate, l.NetAmount, l.TaxAmount, l.TotalAmount))
            .ToList();

        return new CustomerInvoiceDetailDto(
            ToSummary(invoice, DateTimeOffset.UtcNow),
            lines,
            allocatedTotal,
            creditNotesTotal,
            invoice.OpenBalance(allocatedTotal, creditNotesTotal));
    }

    private static CustomerInvoiceSummaryDto ToSummary(CustomerInvoice i, DateTimeOffset asOf) => new(
        i.Id,
        i.InvoiceNumber,
        i.DispatchId,
        i.SalesOrderId,
        i.BranchId,
        i.CustomerId,
        i.InvoiceDate,
        i.DueDate,
        i.Subtotal,
        i.TaxAmount,
        i.ShippingAmount,
        i.TotalAmount,
        i.Status.ToString(),
        i.IsOverdue(asOf));
}
