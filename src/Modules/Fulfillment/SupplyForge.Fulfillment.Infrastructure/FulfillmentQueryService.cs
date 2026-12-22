using Microsoft.EntityFrameworkCore;
using SupplyForge.Fulfillment.Contracts;
using SupplyForge.Fulfillment.Infrastructure.Data;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Shared;

namespace SupplyForge.Fulfillment.Infrastructure;

/// <summary>
/// Fulfillment read side (FUL-001/FUL-002/FUL-010, SAL-051). Branch scope is
/// enforced fail-closed: out-of-scope rows read as not found (BRN-011).
/// </summary>
public sealed class FulfillmentQueryService : IFulfillmentQuery
{
    private static readonly string[] PickingStartedStatuses =
    {
        FulfillmentOrderStatus.Picking,
        FulfillmentOrderStatus.Picked,
        FulfillmentOrderStatus.Packing,
        FulfillmentOrderStatus.Packed,
        FulfillmentOrderStatus.ReadyForDispatch,
        FulfillmentOrderStatus.Dispatched,
    };

    private readonly FulfillmentDbContext _db;
    private readonly IBranchGuard _branchGuard;

    public FulfillmentQueryService(FulfillmentDbContext db, IBranchGuard branchGuard)
    {
        _db = db;
        _branchGuard = branchGuard;
    }

    public async Task<FulfillmentOrderDto?> GetOrderAsync(Guid fulfillmentOrderId, CancellationToken cancellationToken = default)
    {
        FulfillmentOrder? order = await _db.FulfillmentOrders
            .AsNoTracking()
            .Include(o => o.Lines)
            .FirstOrDefaultAsync(o => o.Id == fulfillmentOrderId, cancellationToken);
        return order is null ? null : ToDto(order);
    }

    public async Task<PagedResult<FulfillmentOrderDto>> GetOrdersBySalesOrderAsync(
        Guid salesOrderId,
        int page = Paging.DefaultPage,
        int pageSize = Paging.DefaultPageSize,
        CancellationToken cancellationToken = default)
    {
        if (!Paging.IsValid(page, pageSize))
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize),
                $"page must be >= {Paging.DefaultPage} and 1 <= pageSize <= {Paging.MaxPageSize}.");
        }

        var query = _db.FulfillmentOrders
            .AsNoTracking()
            .Include(o => o.Lines)
            .Where(o => o.SalesOrderId == salesOrderId);

        var total = await query.CountAsync(cancellationToken);
        var orders = await query
            .OrderBy(o => o.WarehouseId)
            .ThenBy(o => o.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);
        return new PagedResult<FulfillmentOrderDto>(orders.Select(ToDto).ToList(), total, page, pageSize);
    }

    public async Task<bool> HasPickingStartedAsync(Guid salesOrderId, CancellationToken cancellationToken = default)
    {
        // IgnoreQueryFilters + explicit branch check: Sales calls this for its
        // own order (already branch-checked there); the guard keeps BRN-011
        // fail-closed if the contexts' scopes ever diverge.
        var statuses = await _db.FulfillmentOrders
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(o => o.SalesOrderId == salesOrderId)
            .Select(o => new { o.Status, o.BranchId })
            .ToListAsync(cancellationToken);
        foreach (var row in statuses)
        {
            _branchGuard.RequireAccess(row.BranchId);
        }

        return statuses.Any(x => PickingStartedStatuses.Contains(x.Status));
    }

    private static FulfillmentOrderDto ToDto(FulfillmentOrder order)
    {
        var now = DateTimeOffset.UtcNow;
        return new FulfillmentOrderDto(
            order.Id,
            order.SalesOrderId,
            order.BranchId,
            order.WarehouseId,
            order.Status,
            order.RequestedDelivery,
            order.AssignedUserId,
            order.RequestedDelivery is { } due && due < now &&
                order.Status is not (FulfillmentOrderStatus.Dispatched or FulfillmentOrderStatus.Cancelled),
            order.Lines
                .OrderBy(l => l.LocationCode, StringComparer.Ordinal)
                .ThenBy(l => l.LocationId)
                .Select(l => new FulfillmentLineDto(
                    l.Id,
                    l.SalesOrderLineId,
                    l.ProductId,
                    l.WarehouseId,
                    l.LocationId,
                    l.LocationCode,
                    l.QtyReserved,
                    l.QtyPicked,
                    l.QtyShort,
                    l.ShortReason))
                .ToList());
    }
}
