using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;

namespace SupplyForge.Finance.Infrastructure.Services;

/// <summary>
/// FIN-040 (P1B): Supplier balance and aging query service.
/// Computes outstanding balance per supplier from SupplierInvoice data,
/// aged into buckets based on DueDate vs as-of date.
/// Branch isolation enforced by FinanceDbContext global query filter (BRN-010/BRN-012).
/// Read-only — no writes, no transaction required.
/// </summary>
public sealed class SupplierBalanceQueryService
{
    private readonly FinanceDbContext _db;

    public SupplierBalanceQueryService(FinanceDbContext db)
    {
        _db = db;
    }

    /// <summary>
    /// Returns the outstanding balance and aging for a supplier as of the given date.
    /// Default as-of = current UTC time.
    /// </summary>
    public async Task<SupplierBalanceDto> GetSupplierBalanceAsync(
        Guid supplierId,
        DateTimeOffset? asOf = null,
        CancellationToken cancellationToken = default)
    {
        var asOfUtc = asOf ?? DateTimeOffset.UtcNow;

        var invoices = await _db.SupplierInvoices
            .Where(i => i.SupplierId == supplierId)
            .Where(i => i.Status != SupplierInvoiceStatus.Paid && i.Status != SupplierInvoiceStatus.Cancelled)
            .Select(i => new { i.TotalAmount, i.DueDate })
            .ToListAsync(cancellationToken);

        var outstanding = invoices.Sum(i => (decimal?)i.TotalAmount) ?? 0m;
        var aging = ComputeAging(invoices.Select(i => (i.TotalAmount, i.DueDate)), asOfUtc);

        return new SupplierBalanceDto(
            SupplierId: supplierId,
            OutstandingBalance: outstanding,
            Current: aging.Current,
            Age1To30: aging.Age1To30,
            Age31To60: aging.Age31To60,
            Age61To90: aging.Age61To90,
            Age90Plus: aging.Age90Plus,
            AsOf: asOfUtc);
    }

    /// <summary>
    /// Returns outstanding balance and aging for all suppliers accessible to the caller.
    /// Branch isolation enforced by FinanceDbContext global query filter.
    /// </summary>
    public async Task<IReadOnlyList<SupplierBalanceDto>> GetAllSupplierBalancesAsync(
        DateTimeOffset? asOf = null,
        CancellationToken cancellationToken = default)
    {
        var asOfUtc = asOf ?? DateTimeOffset.UtcNow;

        var invoices = await _db.SupplierInvoices
            .Where(i => i.Status != SupplierInvoiceStatus.Paid && i.Status != SupplierInvoiceStatus.Cancelled)
            .Select(i => new { i.SupplierId, i.TotalAmount, i.DueDate })
            .ToListAsync(cancellationToken);

        var bySupplier = invoices
            .GroupBy(i => i.SupplierId)
            .Select(g =>
            {
                var outstanding = g.Sum(i => (decimal?)i.TotalAmount) ?? 0m;
                var aging = ComputeAging(g.Select(i => (i.TotalAmount, i.DueDate)), asOfUtc);
                return new SupplierBalanceDto(
                    SupplierId: g.Key,
                    OutstandingBalance: outstanding,
                    Current: aging.Current,
                    Age1To30: aging.Age1To30,
                    Age31To60: aging.Age31To60,
                    Age61To90: aging.Age61To90,
                    Age90Plus: aging.Age90Plus,
                    AsOf: asOfUtc);
            })
            .ToList();

        return bySupplier;
    }

    private static AgingBuckets ComputeAging(
        IEnumerable<(decimal TotalAmount, DateTimeOffset DueDate)> invoices,
        DateTimeOffset asOf)
    {
        var current = 0m;
        var age1To30 = 0m;
        var age31To60 = 0m;
        var age61To90 = 0m;
        var age90Plus = 0m;

        foreach (var inv in invoices)
        {
            var daysOverdue = (asOf.Date - inv.DueDate.Date).Days;
            if (daysOverdue <= 0)
                current += inv.TotalAmount;
            else if (daysOverdue <= 30)
                age1To30 += inv.TotalAmount;
            else if (daysOverdue <= 60)
                age31To60 += inv.TotalAmount;
            else if (daysOverdue <= 90)
                age61To90 += inv.TotalAmount;
            else
                age90Plus += inv.TotalAmount;
        }

        return new AgingBuckets(current, age1To30, age31To60, age61To90, age90Plus);
    }

    private sealed record AgingBuckets(
        decimal Current,
        decimal Age1To30,
        decimal Age31To60,
        decimal Age61To90,
        decimal Age90Plus);
}

/// <summary>
/// FIN-040: Supplier balance and aging result.
/// </summary>
public sealed record SupplierBalanceDto(
    Guid SupplierId,
    decimal OutstandingBalance,
    decimal Current,
    decimal Age1To30,
    decimal Age31To60,
    decimal Age61To90,
    decimal Age90Plus,
    DateTimeOffset AsOf);
