using Microsoft.EntityFrameworkCore;
using SupplyForge.Fulfillment.Infrastructure.Data;
using SupplyForge.Inventory.Contracts.Reservation;
using SupplyForge.MasterData.Contracts.Location;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Sales.Contracts;
using SupplyForge.Shared.Idempotency;

namespace SupplyForge.Fulfillment.Infrastructure;

/// <summary>
/// Pick confirmation (FUL-010…014) and picked-goods return (FUL-040). Each
/// command runs the Fulfillment update and the Inventory pick contract inside
/// the caller's ambient transaction, so stock, reservation and pick-task
/// progress commit or roll back together (MOD-12).
/// </summary>
public sealed partial class FulfillmentService
{
    /// <summary>
    /// Confirms a pick event for one line (FUL-012): the picked quantity moves
    /// Storage→Staging (INV-024) and the line's picked progress advances in the
    /// same transaction. When <paramref name="shortReason"/> is supplied, the
    /// unpicked remainder is short-picked — released to backorder (FUL-013).
    /// Scanned product/location, when supplied, must match the pick task
    /// (FUL-012 wrong-scan rejection).
    /// </summary>
    public async Task ConfirmPickAsync(
        Guid fulfillmentOrderId,
        Guid fulfillmentLineId,
        decimal qtyPicked,
        string? shortReason,
        string idempotencyKey,
        Guid? scannedProductId = null,
        Guid? scannedLocationId = null,
        CancellationToken ct = default)
    {
        if (_reservationCommand is null || !_reservationCommand.IsEnabled)
        {
            throw new InvalidOperationException(
                "Stock reservation is disabled (Inventory:Reservation:Enabled=false); pick confirmation fails closed (FUL-014/INV-024).");
        }

        if (qtyPicked < 0m)
        {
            throw new InvalidOperationException("Picked quantity cannot be negative (FUL-012).");
        }

        await using var session = await _sessionFactory.BeginAsync(ct);

        FulfillmentOrder order = await LoadOrderAsync(fulfillmentOrderId, ct);
        FulfillmentLine line = order.Lines.FirstOrDefault(l => l.Id == fulfillmentLineId)
            ?? throw new InvalidOperationException(
                $"Fulfillment line {fulfillmentLineId} was not found on order {fulfillmentOrderId} (FUL-010).");

        string key = BuildKey($"pick:{fulfillmentLineId}", idempotencyKey);
        string hash = ComputePickHash(fulfillmentLineId, qtyPicked, shortReason, scannedProductId, scannedLocationId, order.SalesOrderId, order.BranchId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on pick confirmation (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this pick confirmation (IDEM-05).");
        }

        if (order.Status is not (FulfillmentOrderStatus.Released or FulfillmentOrderStatus.Picking))
        {
            throw new InvalidOperationException(
                $"Fulfillment order {fulfillmentOrderId} in status '{order.Status}' cannot confirm picks (FUL-010).");
        }

        if (scannedProductId is { } scannedProduct && scannedProduct != line.ProductId)
        {
            throw new InvalidOperationException(
                $"Scanned product {scannedProduct} does not match pick task product {line.ProductId} (FUL-012).");
        }

        if (scannedLocationId is { } scannedLocation && scannedLocation != line.LocationId)
        {
            throw new InvalidOperationException(
                $"Scanned location {scannedLocation} does not match pick task location {line.LocationId} (FUL-012).");
        }

        decimal remaining = line.QtyReserved - line.QtyPicked - line.QtyShort;
        if (qtyPicked > remaining)
        {
            throw new InvalidOperationException(
                $"Picked quantity {qtyPicked} exceeds the remaining pick quantity {remaining} (FUL-012).");
        }

        decimal qtyToBackorder = 0m;
        if (shortReason is not null)
        {
            if (string.IsNullOrWhiteSpace(shortReason) || shortReason.Length > 500)
            {
                throw new InvalidOperationException("A short pick requires a reason (FUL-013).");
            }

            qtyToBackorder = remaining - qtyPicked;
        }

        if (qtyPicked == 0m && qtyToBackorder == 0m)
        {
            throw new InvalidOperationException("Pick confirmation requires a picked or short quantity (FUL-012).");
        }

        Guid stagingLocationId = await ResolveStagingLocationAsync(line.WarehouseId, ct);

        PickReservationResultDto result = await _reservationCommand.PickAsync(
            new PickReservationCommand(
                order.SalesOrderId,
                line.SalesOrderLineId,
                stagingLocationId,
                qtyPicked,
                qtyToBackorder),
            idempotencyKey,
            ct);

        line.QtyPicked += result.QtyPicked;
        line.QtyShort += result.QtyBackordered;
        if (qtyToBackorder > 0m)
        {
            line.ShortReason = shortReason;
        }

        order.Status = order.Lines.All(l => l.QtyPicked + l.QtyShort >= l.QtyReserved)
            ? FulfillmentOrderStatus.Picked
            : FulfillmentOrderStatus.Picking;
        order.UpdatedAt = DateTimeOffset.UtcNow;

        // SAL-031: the first pick confirm moves the Sales Order to
        // "In Fulfillment" in this same transaction (no-op when already there).
        if (_salesStatus is not null)
        {
            await _salesStatus.AdvanceFulfillmentStatusAsync(
                order.SalesOrderId, SalesOrderStatusCodes.InFulfillment, idempotencyKey, ct);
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
                $"Fulfillment order {fulfillmentOrderId} was modified concurrently; rejected (concurrency conflict).", ex);
        }
        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "FulfillmentPickConfirmed",
            entityType: "FulfillmentOrder",
            entityId: fulfillmentOrderId.ToString(),
            branchId: order.BranchId.ToString(),
            detailsJson: fulfillmentLineId.ToString(),
            ct);
        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Returns picked goods from Staging to Storage for one line (FUL-040):
    /// the picked-reserved quantity moves back to unpicked-reserved in the
    /// same transaction as the pick-task progress.
    /// </summary>
    public async Task ReturnPickedAsync(
        Guid fulfillmentOrderId,
        Guid fulfillmentLineId,
        decimal qty,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        if (_reservationCommand is null || !_reservationCommand.IsEnabled)
        {
            throw new InvalidOperationException(
                "Stock reservation is disabled (Inventory:Reservation:Enabled=false); picked return fails closed (FUL-040/INV-024).");
        }

        if (qty <= 0m)
        {
            throw new InvalidOperationException("Returned quantity must be positive (FUL-040).");
        }

        await using var session = await _sessionFactory.BeginAsync(ct);

        FulfillmentOrder order = await LoadOrderAsync(fulfillmentOrderId, ct);
        FulfillmentLine line = order.Lines.FirstOrDefault(l => l.Id == fulfillmentLineId)
            ?? throw new InvalidOperationException(
                $"Fulfillment line {fulfillmentLineId} was not found on order {fulfillmentOrderId} (FUL-040).");

        string key = BuildKey($"return:{fulfillmentLineId}", idempotencyKey);
        string hash = ComputeReturnHash(fulfillmentLineId, qty, order.SalesOrderId, order.BranchId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on picked return (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this picked return (IDEM-05).");
        }

        if (qty > line.QtyPicked)
        {
            throw new InvalidOperationException(
                $"Return quantity {qty} exceeds picked quantity {line.QtyPicked} (FUL-040).");
        }

        await _reservationCommand.ReturnPickedAsync(
            order.SalesOrderId, line.SalesOrderLineId, qty, idempotencyKey, ct);

        line.QtyPicked -= qty;
        if (order.Status is FulfillmentOrderStatus.Picked or FulfillmentOrderStatus.Packing
            or FulfillmentOrderStatus.Packed or FulfillmentOrderStatus.ReadyForDispatch)
        {
            order.Status = FulfillmentOrderStatus.Picking;
        }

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
            actorId: _currentUser.UserId?.ToString(),
            action: "FulfillmentPickedReturned",
            entityType: "FulfillmentOrder",
            entityId: fulfillmentOrderId.ToString(),
            branchId: order.BranchId.ToString(),
            detailsJson: fulfillmentLineId.ToString(),
            ct);
        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    /// <summary>
    /// First active, unblocked Staging location of the warehouse in (Code, Id)
    /// order — deterministic (FUL-014). Fails closed when none exists.
    /// </summary>
    private async Task<Guid> ResolveStagingLocationAsync(Guid warehouseId, CancellationToken ct)
    {
        IReadOnlyList<WarehouseLocationDto> locations =
            await _locationQuery.GetLocationsByWarehouseAsync(warehouseId, ct);
        return locations.FirstOrDefault(l =>
                l.Type == LocationTypes.Staging && l.IsActive && !l.IsBlocked)?.Id
            ?? throw new InvalidOperationException(
                $"Warehouse {warehouseId} has no active staging location (FUL-014).");
    }
}
