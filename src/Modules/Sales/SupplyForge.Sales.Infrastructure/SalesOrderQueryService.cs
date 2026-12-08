using Microsoft.EntityFrameworkCore;
using SupplyForge.Sales.Contracts;
using SupplyForge.Sales.Infrastructure.Data;

namespace SupplyForge.Sales.Infrastructure;

/// <summary>
/// Production implementation of <see cref="ISalesOrderQuery"/> (MOD-2). Reads a
/// Sales Order summary/detail from the sales schema under the ambient branch
/// scope, so other modules need not reference the Sales implementation.
/// Out-of-scope rows are hidden by the DbContext global query filter
/// (BRN-011…014).
/// </summary>
public sealed class SalesOrderQueryService : ISalesOrderQuery
{
    private readonly SalesDbContext _db;

    public SalesOrderQueryService(SalesDbContext db)
    {
        _db = db;
    }

    public async Task<SalesOrderSummaryDto?> GetSalesOrderAsync(
        Guid salesOrderId,
        CancellationToken cancellationToken = default)
    {
        return await _db.SalesOrders
            .Where(o => o.Id == salesOrderId)
            .Select(o => new SalesOrderSummaryDto(
                o.Id,
                o.OrderNumber,
                o.BranchId,
                o.CustomerId,
                o.Status,
                o.Lines.Sum(l => l.TotalAmount)))
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<SalesOrderDetailDto?> GetSalesOrderDetailAsync(
        Guid salesOrderId,
        CancellationToken cancellationToken = default)
    {
        var order = await _db.SalesOrders
            .Where(o => o.Id == salesOrderId)
            .Select(o => new SalesOrderDetailDto(
                o.Id,
                o.OrderNumber,
                o.BranchId,
                o.CustomerId,
                o.BillingAddressId,
                o.ShippingAddressId,
                o.Terms,
                o.RequestedDelivery,
                o.Notes,
                o.Status,
                o.CreatedAt,
                o.UpdatedAt,
                o.Lines
                    .OrderBy(l => l.Id)
                    .Select(l => new SalesOrderLineDto(
                        l.Id, l.ProductId, l.Qty, l.Unit, l.UnitPrice, l.Discount,
                        l.TaxRate, l.NetAmount, l.TaxAmount, l.TotalAmount))
                    .ToList()))
            .FirstOrDefaultAsync(cancellationToken);

        return order;
    }
}