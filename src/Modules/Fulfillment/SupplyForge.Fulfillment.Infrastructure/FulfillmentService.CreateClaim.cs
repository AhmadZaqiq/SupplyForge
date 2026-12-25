using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Fulfillment.Contracts;
using SupplyForge.Fulfillment.Infrastructure.Data;
using SupplyForge.Inventory.Contracts.Reservation;
using SupplyForge.MasterData.Contracts.Location;
using SupplyForge.MasterData.Contracts.Warehouse;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Sales.Contracts;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Outbox;
using SupplyForge.Shipping.Contracts;

namespace SupplyForge.Fulfillment.Infrastructure;

/// <summary>
/// Fulfillment command service (FUL-001…014, FUL-020…040). Every command runs
/// in one ambient transaction (ADR-003): the Fulfillment mutation, the
/// idempotency claim and the audit write — and, for pick/dispatch, the
/// Inventory contract calls — commit or roll back together (MOD-12).
/// Branch access is checked fail-closed via <see cref="IBranchGuard"/>
/// (BRN-011…014); out-of-scope reads surface as not found.
/// </summary>
public sealed partial class FulfillmentService
{
    private readonly FulfillmentDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IIdempotencyStore _idempotency;
    private readonly IBranchGuard _branchGuard;
    private readonly IAuditWriter _audit;
    private readonly IDbSessionFactory _sessionFactory;
    private readonly ISalesOrderQuery _salesOrderQuery;
    private readonly IReservationQuery _reservationQuery;
    private readonly IReservationCommand? _reservationCommand;
    private readonly ILocationQuery _locationQuery;
    private readonly IWarehouseQuery _warehouseQuery;
    private readonly IOutbox? _outbox;
    private readonly ISalesOrderStatusCommand? _salesStatus;
    private readonly ICarrierQuery? _carrierQuery;

    public FulfillmentService(
        FulfillmentDbContext db,
        ICurrentUser currentUser,
        IIdempotencyStore idempotency,
        IBranchGuard branchGuard,
        IAuditWriter audit,
        IDbSessionFactory sessionFactory,
        ISalesOrderQuery salesOrderQuery,
        IReservationQuery reservationQuery,
        ILocationQuery locationQuery,
        IWarehouseQuery warehouseQuery,
        IReservationCommand? reservationCommand = null,
        IOutbox? outbox = null,
        ISalesOrderStatusCommand? salesStatus = null,
        ICarrierQuery? carrierQuery = null)
    {
        _db = db;
        _currentUser = currentUser;
        _idempotency = idempotency;
        _branchGuard = branchGuard;
        _audit = audit;
        _sessionFactory = sessionFactory;
        _salesOrderQuery = salesOrderQuery;
        _reservationQuery = reservationQuery;
        _locationQuery = locationQuery;
        _warehouseQuery = warehouseQuery;
        _reservationCommand = reservationCommand;
        _outbox = outbox;
        _salesStatus = salesStatus;
        _carrierQuery = carrierQuery;
    }

    /// <summary>
    /// Creates one fulfillment order per warehouse with active reservations
    /// for a confirmed Sales Order (FUL-001), snapshotting the pick list in
    /// location-path order (FUL-010). Idempotent by key: a replay returns the
    /// existing order ids. Re-creating for a warehouse that already has an
    /// order returns that order unchanged (one order per warehouse, FUL-001).
    /// </summary>
    public async Task<IReadOnlyList<Guid>> CreateFromSalesOrderAsync(
        Guid salesOrderId,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("create", idempotencyKey);

        // Need branch for hash - fetch sales order first (read-only)
        SalesOrderDetailDto? order = await _salesOrderQuery.GetSalesOrderDetailAsync(salesOrderId, ct);
        if (order is null)
        {
            throw new InvalidOperationException(
                $"Sales order {salesOrderId} was not found in the caller's branch scope (FUL-001/BRN-011).");
        }
        string hash = ComputeCreateHash(salesOrderId, order.BranchId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                {
                    var existing = await ExistingOrderIdsAsync(salesOrderId, ct);
                    await session.CommitAsync(ct);
                    return existing;
                }
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on fulfillment create (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this fulfillment create (IDEM-05).");
        }

        _branchGuard.RequireAccess(order.BranchId);

        if (order.Status is not (SalesOrderStatusCodes.Confirmed or SalesOrderStatusCodes.InFulfillment or SalesOrderStatusCodes.PartiallyShipped))
        {
            throw new InvalidOperationException(
                $"Sales order {salesOrderId} in status '{order.Status}' cannot enter fulfillment (FUL-001/SAL-031).");
        }

        IReadOnlyList<ReservationInfoDto> reservations =
            await _reservationQuery.GetActiveReservationsAsync(salesOrderId, ct);
        var demand = reservations
            .Select(r => (Reservation: r, UnpickedQty: r.Qty - r.PickedQty))
            .Where(x => x.UnpickedQty > 0m)
            .ToList();
        if (demand.Count == 0)
        {
            throw new InvalidOperationException(
                $"Sales order {salesOrderId} has no active stock reservations to fulfill (FUL-001/INV-020).");
        }

        var warehouses = await _warehouseQuery.GetWarehousesByBranchAsync(order.BranchId, ct);
        var warehouseById = warehouses.ToDictionary(w => w.Id);

        var resultIds = new List<Guid>();
        foreach (var group in demand.GroupBy(x => x.Reservation.WarehouseId))
        {
            if (!warehouseById.TryGetValue(group.Key, out var warehouse) || warehouse.BranchId != order.BranchId)
            {
                throw new InvalidOperationException(
                    $"Reservation warehouse {group.Key} is outside the selling branch (FUL-001/BRN-011 same-branch only).");
            }

            FulfillmentOrder? existing = await _db.FulfillmentOrders
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(o => o.SalesOrderId == salesOrderId && o.WarehouseId == group.Key, ct);
            if (existing is not null)
            {
                resultIds.Add(existing.Id);
                continue;
            }

            IReadOnlyList<WarehouseLocationDto> locations =
                await _locationQuery.GetLocationsByWarehouseAsync(group.Key, ct);
            var locationById = locations.ToDictionary(l => l.Id);

            var now = DateTimeOffset.UtcNow;
            var fulfillmentOrder = new FulfillmentOrder
            {
                Id = Guid.NewGuid(),
                SalesOrderId = salesOrderId,
                BranchId = order.BranchId,
                WarehouseId = group.Key,
                Status = FulfillmentOrderStatus.Pending,
                RequestedDelivery = order.RequestedDelivery,
                CreatedAt = now,
            };

            // FUL-010: pick list in path order — by location code, then id.
            foreach (var item in group
                .OrderBy(x => LocationCode(x.Reservation.LocationId, locationById), StringComparer.Ordinal)
                .ThenBy(x => x.Reservation.LocationId))
            {
                var reservation = item.Reservation;
                var locationCode = LocationCode(reservation.LocationId, locationById);
                fulfillmentOrder.Lines.Add(new FulfillmentLine
                {
                    Id = Guid.NewGuid(),
                    SalesOrderLineId = reservation.SalesOrderLineId,
                    ProductId = reservation.ProductId,
                    WarehouseId = reservation.WarehouseId,
                    LocationId = reservation.LocationId,
                    LocationCode = locationCode,
                    QtyReserved = item.UnpickedQty,
                    QtyPicked = 0m,
                    QtyShort = 0m,
                });
            }

            _db.FulfillmentOrders.Add(fulfillmentOrder);
            resultIds.Add(fulfillmentOrder.Id);

            await _audit.WriteAsync(
                actorType: "User",
                actorId: _currentUser.UserId?.ToString(),
                action: "FulfillmentOrderCreated",
                entityType: "FulfillmentOrder",
                entityId: fulfillmentOrder.Id.ToString(),
                branchId: order.BranchId.ToString(),
                detailsJson: null,
                ct);
        }

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            await session.RollbackAsync(ct);
            await _idempotency.ReleaseAsync(key, ct);
            throw new ConcurrencyConflictException(
                $"Fulfillment orders for sales order {salesOrderId} were modified concurrently; rejected (concurrency conflict).", ex);
        }
        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
        return resultIds;
    }

    /// <summary>
    /// Claims a pending fulfillment order for the current user and releases it
    /// to the warehouse floor (FUL-011, FUL-002 Pending→Released). Re-claiming
    /// by the same user is a no-op success; another user's claim fails closed.
    /// </summary>
    public async Task ClaimAsync(Guid fulfillmentOrderId, string idempotencyKey, CancellationToken ct = default)
    {
        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        FulfillmentOrder order = await LoadOrderAsync(fulfillmentOrderId, ct);

        string key = BuildKey($"claim:{fulfillmentOrderId}", idempotencyKey);
        string hash = ComputeHash(fulfillmentOrderId, order.SalesOrderId, order.BranchId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on fulfillment claim (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this fulfillment claim (IDEM-05).");
        }

        Guid userId = _currentUser.UserId
            ?? throw new InvalidOperationException("Claiming a fulfillment order requires an authenticated user (FUL-011).");

        if (order.AssignedUserId == userId &&
            order.Status is FulfillmentOrderStatus.Released or FulfillmentOrderStatus.Picking
                or FulfillmentOrderStatus.Picked or FulfillmentOrderStatus.Packing
                or FulfillmentOrderStatus.Packed or FulfillmentOrderStatus.ReadyForDispatch)
        {
            await _idempotency.CompleteAsync(key, null, ct);
            await session.CommitAsync(ct);
            return;
        }

        if (order.Status != FulfillmentOrderStatus.Pending || order.AssignedUserId is not null)
        {
            throw new InvalidOperationException(
                $"Fulfillment order {fulfillmentOrderId} in status '{order.Status}' cannot be claimed (FUL-011).");
        }

        order.Status = FulfillmentOrderStatus.Released;
        order.AssignedUserId = userId;
        order.UpdatedAt = DateTimeOffset.UtcNow;

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            await session.RollbackAsync(ct);
            await _idempotency.ReleaseAsync(key, ct);
            throw new ConcurrencyConflictException(
                $"Fulfillment order {fulfillmentOrderId} was modified concurrently; rejected (concurrency conflict).", ex);
        }
        await _audit.WriteAsync(
            actorType: "User",
            actorId: userId.ToString(),
            action: "FulfillmentOrderClaimed",
            entityType: "FulfillmentOrder",
            entityId: fulfillmentOrderId.ToString(),
            branchId: order.BranchId.ToString(),
            detailsJson: null,
            ct);
        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    private async Task<List<Guid>> ExistingOrderIdsAsync(Guid salesOrderId, CancellationToken ct)
    {
        return await _db.FulfillmentOrders
            .IgnoreQueryFilters()
            .Where(o => o.SalesOrderId == salesOrderId)
            .OrderBy(o => o.WarehouseId)
            .Select(o => o.Id)
            .ToListAsync(ct);
    }

    private async Task<FulfillmentOrder> LoadOrderAsync(Guid fulfillmentOrderId, CancellationToken ct)
    {
        FulfillmentOrder? order = await _db.FulfillmentOrders
            .IgnoreQueryFilters()
            .Include(o => o.Lines)
            .FirstOrDefaultAsync(o => o.Id == fulfillmentOrderId, ct);
        if (order is null)
        {
            throw new InvalidOperationException(
                $"Fulfillment order {fulfillmentOrderId} was not found (FUL-001/BRN-011).");
        }

        _branchGuard.RequireAccess(order.BranchId);
        return order;
    }

    private static string LocationCode(Guid locationId, IReadOnlyDictionary<Guid, WarehouseLocationDto> locations) =>
        locations.TryGetValue(locationId, out var location)
            ? location.Code
            : throw new InvalidOperationException(
                $"Reserved location {locationId} does not exist in its warehouse (FUL-010/INV-100).");

    private string BuildKey(string commandType, string idempotencyKey)
    {
        string userId = _currentUser.UserId?.ToString() ?? "anonymous";
        return $"fulfillment:{commandType}:{userId}:{idempotencyKey}";
    }

    private static string ComputeHash(Guid fulfillmentOrderId, Guid salesOrderId, Guid branchId)
    {
        var sb = new StringBuilder();
        sb.Append(fulfillmentOrderId);
        sb.Append('|');
        sb.Append(salesOrderId);
        sb.Append('|');
        sb.Append(branchId);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash);
    }

    private static string ComputePackageHash(
        Guid fulfillmentOrderId,
        IReadOnlyList<PackageLineInput> lines,
        string? code,
        decimal? weightKg,
        decimal? lengthCm,
        decimal? widthCm,
        decimal? heightCm,
        Guid salesOrderId,
        Guid branchId)
    {
        var sb = new StringBuilder();
        sb.Append(fulfillmentOrderId).Append('|');
        sb.Append(salesOrderId).Append('|');
        sb.Append(branchId).Append('|');
        foreach (var line in lines.OrderBy(l => l.SalesOrderLineId))
        {
            sb.Append(line.SalesOrderLineId).Append(':').Append(line.Qty).Append(';');
        }
        if (!string.IsNullOrWhiteSpace(code)) sb.Append("code:").Append(code).Append('|');
        if (weightKg.HasValue) sb.Append("w:").Append(weightKg.Value).Append('|');
        if (lengthCm.HasValue) sb.Append("l:").Append(lengthCm.Value).Append('|');
        if (widthCm.HasValue) sb.Append("w:").Append(widthCm.Value).Append('|');
        if (heightCm.HasValue) sb.Append("h:").Append(heightCm.Value).Append('|');
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash);
    }

    private static string ComputeDispatchHash(
        Guid fulfillmentOrderId,
        IReadOnlyList<DispatchLineInput>? lines,
        Guid? carrierId,
        string? trackingNumber,
        Guid salesOrderId,
        Guid branchId)
    {
        var sb = new StringBuilder();
        sb.Append(fulfillmentOrderId).Append('|');
        sb.Append(salesOrderId).Append('|');
        sb.Append(branchId).Append('|');
        if (lines is not null)
        {
            foreach (var line in lines.OrderBy(l => l.SalesOrderLineId))
            {
                sb.Append(line.SalesOrderLineId).Append(':').Append(line.Qty).Append(';');
            }
        }
        if (carrierId.HasValue) sb.Append("carrier:").Append(carrierId.Value).Append('|');
        if (!string.IsNullOrWhiteSpace(trackingNumber)) sb.Append("track:").Append(trackingNumber).Append('|');
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash);
    }

    private static string ComputePickHash(
        Guid fulfillmentLineId,
        decimal qtyPicked,
        string? shortReason,
        Guid? scannedProductId,
        Guid? scannedLocationId,
        Guid salesOrderId,
        Guid branchId)
    {
        var sb = new StringBuilder();
        sb.Append(fulfillmentLineId).Append('|');
        sb.Append(salesOrderId).Append('|');
        sb.Append(branchId).Append('|');
        sb.Append("qty:").Append(qtyPicked).Append('|');
        if (!string.IsNullOrWhiteSpace(shortReason)) sb.Append("short:").Append(shortReason).Append('|');
        if (scannedProductId.HasValue) sb.Append("prod:").Append(scannedProductId.Value).Append('|');
        if (scannedLocationId.HasValue) sb.Append("loc:").Append(scannedLocationId.Value).Append('|');
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash);
    }

    private static string ComputeReturnHash(
        Guid fulfillmentLineId,
        decimal qty,
        Guid salesOrderId,
        Guid branchId)
    {
        var sb = new StringBuilder();
        sb.Append(fulfillmentLineId).Append('|');
        sb.Append(salesOrderId).Append('|');
        sb.Append(branchId).Append('|');
        sb.Append("qty:").Append(qty);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash);
    }

    private static string ComputeCreateHash(Guid salesOrderId, Guid branchId)
    {
        var sb = new StringBuilder();
        sb.Append(salesOrderId).Append('|');
        sb.Append(branchId);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash);
    }
}
