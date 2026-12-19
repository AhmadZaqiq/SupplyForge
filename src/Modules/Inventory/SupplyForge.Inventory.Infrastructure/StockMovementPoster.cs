using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SupplyForge.Inventory.Domain;
using SupplyForge.Inventory.Infrastructure.Data;
using SupplyForge.MasterData.Contracts.Location;
using SupplyForge.MasterData.Contracts.Warehouse;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Reporting.Contracts;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Outbox;

namespace SupplyForge.Inventory.Infrastructure;

public sealed class StockMovementPoster
{
    private readonly InventoryDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly ICorrelationIdProvider _correlationIdProvider;
    private readonly IIdempotencyStore _idempotency;
    private readonly IWarehouseBranchResolver _warehouseBranchResolver;
    private readonly ILocationQuery _locationQuery;
    private readonly IBranchGuard _branchGuard;
    private readonly InventoryReservationOptions _reservationOptions;
    private readonly IOutbox _outbox;
    private readonly IDbSessionFactory _sessionFactory;

    public StockMovementPoster(
        InventoryDbContext db,
        ICurrentUser currentUser,
        ICorrelationIdProvider correlationIdProvider,
        IIdempotencyStore idempotency,
        IWarehouseBranchResolver warehouseBranchResolver,
        ILocationQuery locationQuery,
        IBranchGuard branchGuard,
        IOptions<InventoryReservationOptions> reservationOptions,
        IOutbox outbox,
        IDbSessionFactory sessionFactory)
    {
        _db = db;
        _currentUser = currentUser;
        _correlationIdProvider = correlationIdProvider;
        _idempotency = idempotency;
        _warehouseBranchResolver = warehouseBranchResolver;
        _locationQuery = locationQuery;
        _branchGuard = branchGuard;
        _reservationOptions = reservationOptions.Value;
        _outbox = outbox;
        _sessionFactory = sessionFactory;
    }

    public async Task PostAsync(StockMovement movement, string idempotencyKey, string payloadHash, CancellationToken ct = default)
        => await PostAsync(movement, idempotencyKey, payloadHash, consumeReservation: false, publishReportingEvents: true, ct: ct);

    /// <summary>
    /// Posts a stock movement. When <paramref name="consumeReservation"/> is true the
    /// outbound reserved-stock check is skipped: the caller (reservation consumption,
    /// INV-026) has already decremented <c>StockBalance.Reserved</c> in this same
    /// transaction, so the movement legitimately consumes reserved stock.
    /// </summary>
    public async Task PostAsync(StockMovement movement, string idempotencyKey, string payloadHash, bool consumeReservation, CancellationToken ct = default, bool publishReportingEvents = true)
    {
        ValidateMovementTypeAndSign(movement);

        Guid? warehouseBranchId = await _warehouseBranchResolver.GetBranchIdAsync(movement.WarehouseId, ct);
        if (warehouseBranchId is null)
        {
            throw new BranchNotFoundException($"Warehouse {movement.WarehouseId} not found (BRN-012).");
        }
        _branchGuard.RequireAccess(warehouseBranchId.Value);

        movement.BranchId = warehouseBranchId.Value;
        movement.CreatedByUserId = _currentUser.UserId;
        movement.CorrelationId = _correlationIdProvider.GetCorrelationId();

        await ValidateLocationAsync(movement, ct);

        // Create an ambient session if the caller hasn't already. Production callers
        // (GoodsReceiptService, ReservationService, …) own the session; this becomes
        // a nested session whose commit is a no-op. Tests without a caller session
        // get their own session that is committed below, so fresh contexts can read
        // the committed data.
        await using var session = await _sessionFactory.BeginAsync(ct);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(idempotencyKey, payloadHash, ct);
        if (claim.Status == IdempotencyClaimStatus.AlreadyCompleted)
        {
            return;
        }
        if (claim.Status == IdempotencyClaimStatus.PayloadMismatch)
        {
            throw new InvalidOperationException("Idempotency payload mismatch (IDEM-04).");
        }
        if (claim.Status == IdempotencyClaimStatus.InProgress)
        {
            throw new InvalidOperationException("Idempotency key in progress (IDEM-05).");
        }

        Guid movementId = movement.MovementId;
        var balanceKey = (movement.ProductId, movement.WarehouseId, movement.LocationId);

        const int MaxRetries = 10;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await PostInternalAsync(movement, consumeReservation, publishReportingEvents, ct);
            }
            catch (Exception ex) when (
                attempt < MaxRetries - 1
                && (ex is DbUpdateException dbEx && IsPrimaryKeyViolation(dbEx)
                    || ex is DbUpdateConcurrencyException))
            {
                // Transient concurrency failure (e.g. two posts racing the same
                // StockBalance insert): KEEP the claim and retry. The old code
                // released the claim here before retrying, so the retry's
                // CompleteAsync found no row and silently no-oped — the key
                // stayed un-completed and a later client retry could claim it
                // anew and post a second movement (CRIT-01 / IDEM-05).
                await DetachFailedEntitiesAsync(movementId, balanceKey);
                await Task.Delay(Random.Shared.Next(10, 50), ct);
                continue;
            }
            catch
            {
                // Terminal failure: SaveChanges never completed, so no movement
                // was persisted. Release the claim so a corrected retry can
                // claim the key anew (IDEM-03 / IDEM_03 test). CompleteAsync is
                // deliberately NOT reachable from here.
                //
                // A 1205 (deadlock) victim's transaction is already rolled back by
                // SQL Server, so ReleaseAsync (same ambient TXN) would itself fail;
                // swallow that so the ORIGINAL exception propagates and the caller
                // can retry the whole operation in a fresh ambient transaction
                // (D-14 §6). For a non-deadlock terminal failure the TXN is alive
                // and the release succeeds exactly as before.
                try
                {
                    await _idempotency.ReleaseAsync(idempotencyKey, ct);
                }
                catch
                {
                    // Swallowed: either the release succeeded, or the ambient TXN
                    // is dead (1205) and the claim row is already rolled back.
                }

                throw;
            }

            // The movement is persisted — complete the claim. A failure here must
            // never release the claim: the side effect already happened, and a
            // released key would let a replay post a duplicate movement.
            await _idempotency.CompleteAsync(idempotencyKey, null, ct);
            await session.CommitAsync(ct);
            return;
        }
    }

    /// <summary>
    /// Central movement-type/sign invariant (INV-040). Every movement type has a
    /// fixed direction: inbound types require a positive quantity, outbound types
    /// require a negative quantity, and zero is never a valid movement. This is the
    /// single enforcement boundary so a future caller cannot bypass the per-orchestrator
    /// checks by invoking the poster directly.
    /// </summary>
    private static void ValidateMovementTypeAndSign(StockMovement movement)
    {
        bool isInbound = movement.Qty > 0m;
        bool isOutbound = movement.Qty < 0m;

        if (!isInbound && !isOutbound)
        {
            throw new InvalidOperationException(
                "Movement quantity must be non-zero; zero movements are not permitted (INV-040).");
        }

        bool signValid = movement.MovementType switch
        {
            StockMovement.MovementTypes.Receipt => isInbound,
            StockMovement.MovementTypes.TransferIn => isInbound,
            StockMovement.MovementTypes.AdjustmentIn => isInbound,
            StockMovement.MovementTypes.OpeningBalance => isInbound,
            StockMovement.MovementTypes.Issue => isOutbound,
            StockMovement.MovementTypes.TransferOut => isOutbound,
            StockMovement.MovementTypes.AdjustmentOut => isOutbound,
            _ => throw new InvalidOperationException(
                $"Unknown movement type '{movement.MovementType}' (INV-040).")
        };

        if (!signValid)
        {
            throw new InvalidOperationException(
                $"Movement type '{movement.MovementType}' is incompatible with quantity {movement.Qty}; " +
                $"{(isInbound ? "inbound types require a positive quantity" : "outbound types require a negative quantity")} (INV-040).");
        }
    }

    /// <summary>
    /// Validates that the movement's location exists, belongs to the movement's
    /// warehouse, is active, and is not blocked (INV-100, BRN-012), then applies
    /// the INV-091 Returns-location inbound restriction. Runs before any idempotency
    /// claim or persistence so a rejected movement leaves no trace.
    /// </summary>
    private async Task ValidateLocationAsync(StockMovement movement, CancellationToken ct)
    {
        var locationInfos = await _locationQuery.GetLocationInfosAsync(
            new[] { movement.LocationId }, ct);

        if (!locationInfos.TryGetValue(movement.LocationId, out var info))
        {
            throw new InvalidOperationException(
                $"Location {movement.LocationId} does not exist (INV-100).");
        }

        if (info.WarehouseId != movement.WarehouseId)
        {
            throw new InvalidOperationException(
                $"Location {movement.LocationId} belongs to warehouse {info.WarehouseId}, not {movement.WarehouseId} (BRN-012).");
        }

        if (!info.IsActive)
        {
            throw new InvalidOperationException(
                $"Location {movement.LocationId} is inactive (INV-100).");
        }

        if (info.IsBlocked)
        {
            throw new InvalidOperationException(
                $"Location {movement.LocationId} is blocked (INV-100).");
        }

        // INV-091: Reject Returns-location inbound movements without an authorized
        // source document and reason. In P1 no customer-return workflow exists
        // (INV-090) and no Adjustment→Returns path (TD-7), so all inbound to a
        // Returns location is rejected. Outbound from Returns is allowed.
        if (movement.Qty > 0m && info.Type == LocationTypes.Returns)
        {
            throw new InvalidOperationException(
                "Returns-location inbound movements require an authorized source document and reason (INV-091).");
        }
    }

    private async Task DetachFailedEntitiesAsync(Guid movementId, (Guid ProductId, Guid WarehouseId, Guid LocationId) balanceKey)
    {
        var movementEntry = _db.ChangeTracker.Entries<StockMovement>()
            .FirstOrDefault(e => e.Entity.MovementId == movementId);
        if (movementEntry != null)
        {
            movementEntry.State = EntityState.Detached;
        }

        var balanceEntry = _db.ChangeTracker.Entries<StockBalance>()
            .FirstOrDefault(e => e.Entity.ProductId == balanceKey.ProductId
                              && e.Entity.WarehouseId == balanceKey.WarehouseId
                              && e.Entity.LocationId == balanceKey.LocationId);
        if (balanceEntry != null)
        {
            balanceEntry.State = EntityState.Detached;
        }

        var costEntry = _db.ChangeTracker.Entries<ProductCost>()
            .FirstOrDefault(e => e.Entity.ProductId == balanceKey.ProductId
                              && e.Entity.WarehouseId == balanceKey.WarehouseId);
        if (costEntry != null)
        {
            costEntry.State = EntityState.Detached;
        }

        // D-14: the inbound path runs the BackorderAllocator, which adds Reservation
        // rows and updates Backorder rows. Nothing was committed (SaveChanges threw),
        // so detach every tracked Reservation/Backorder before the retry re-reads them
        // fresh from the database — otherwise the retry would re-add duplicates.
        foreach (var reservationEntry in _db.ChangeTracker.Entries<Reservation>().ToList())
        {
            reservationEntry.State = EntityState.Detached;
        }
        foreach (var backorderEntry in _db.ChangeTracker.Entries<Backorder>().ToList())
        {
            backorderEntry.State = EntityState.Detached;
        }
    }

    private async Task PostInternalAsync(StockMovement movement, bool consumeReservation, bool publishReportingEvents, CancellationToken ct)
    {
        // D-14 defect #1/#2 remediation (brief §15): when reservations are
        // enabled and this movement increases stock, the allocator's wide
        // (ProductId, WarehouseId) balance lock must be acquired BEFORE the
        // single-row balance lock below, in sorted ascending order — the old
        // draft order (single row, then allocator locks ALL balances) inverted
        // lock order against concurrent posters and deadlocked (1205).
        // Cheap gate first: with no pending Backorder rows for this
        // product+warehouse there is nothing to allocate, so neither the wide
        // lock nor the allocator runs (legacy-identical contention profile).
        // Lock order overall stays: balances (sorted) → ProductCost.
        bool allocateBackorders = false;
        if (movement.Qty > 0m && _reservationOptions.Enabled)
        {
            allocateBackorders = await _db.Backorders.AnyAsync(
                b => b.ProductId == movement.ProductId
                    && b.WarehouseId == movement.WarehouseId
                    && b.Status == BackorderStatus.Pending,
                ct);
            if (allocateBackorders)
            {
                await _db.StockBalances
                    .FromSqlInterpolated($"SELECT * FROM inventory.StockBalance WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE ProductId = {movement.ProductId} AND WarehouseId = {movement.WarehouseId} ORDER BY ProductId, WarehouseId, LocationId")
                    .AsTracking()
                    .ToListAsync(ct);
            }
        }

        StockBalance? existing = await _db.StockBalances
            .FromSqlInterpolated($"SELECT * FROM inventory.StockBalance WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE ProductId = {movement.ProductId} AND WarehouseId = {movement.WarehouseId} AND LocationId = {movement.LocationId}")
            .AsTracking()
            .FirstOrDefaultAsync(ct);

        if (existing is null)
        {
            if (movement.Qty < 0)
            {
                throw new InvalidOperationException("Negative stock not allowed (INV-NEG).");
            }
            StockBalance balance = new StockBalance
            {
                ProductId = movement.ProductId,
                WarehouseId = movement.WarehouseId,
                LocationId = movement.LocationId,
                OnHand = movement.Qty,
                CreatedAt = movement.CreatedAt,
                UpdatedAt = movement.CreatedAt,
                Version = 1,
            };
            _db.StockBalances.Add(balance);
        }
        else
        {
            decimal newOnHand = existing.OnHand + movement.Qty;
            if (newOnHand < 0)
            {
                throw new InvalidOperationException("Negative stock not allowed (INV-NEG).");
            }
            // D-14: outbound movements (Issue/TransferOut/AdjustmentOut) may not
            // consume stock that is reserved. Reservation consumption (INV-026) is
            // the only exception — the caller already decremented Reserved.
            if (!consumeReservation && movement.Qty < 0 && newOnHand - existing.Reserved < 0)
            {
                throw new InvalidOperationException(
                    "Cannot issue/transfer/adjust reserved stock; available = OnHand - Reserved (INV-020, D-14).");
            }
            existing.OnHand = newOnHand;
            existing.UpdatedAt = movement.CreatedAt;
            if (publishReportingEvents)
            {
                existing.Version++;
            }
        }

        ProductCost productCost = await GetOrCreateProductCostAsync(movement, ct);
        bool costIsNew = _db.Entry(productCost).State == EntityState.Added;
        ApplyWacLogic(movement, productCost);
        productCost.UpdatedAt = movement.CreatedAt;
        if (!costIsNew && publishReportingEvents)
        {
            productCost.Version++;
        }

        // D-14 §3a: any stock increase must re-allocate to the oldest pending demand
        // (FIFO, INV-022) in the SAME ambient transaction and balance-lock protocol.
        // The allocator only mutates the context; the SaveChanges below persists the
        // movement, the balance change and the allocation atomically.
        // The wide sorted lock was already taken above (defect #1/#2 remediation);
        // the allocator re-reads the same held rows. Skipped entirely when no
        // pending backorder existed at the gate check.
        if (allocateBackorders)
        {
            await BackorderAllocator.AllocateAsync(_db, _locationQuery, movement.ProductId, movement.WarehouseId, ct);
        }

        _db.StockMovements.Add(movement);
        await _db.SaveChangesAsync(ct);

        if (publishReportingEvents)
        {
            // Publish full-state events in the same ambient transaction as the
            // domain change (atomically via shared SQL transaction — see §2.3).
            await _outbox.EnqueueAsync(
                "StockBalanceState",
                JsonSerializer.Serialize(new StockBalanceStateV1(
                    movement.ProductId,
                    movement.WarehouseId,
                    movement.LocationId,
                    movement.BranchId,
                    existing is null ? movement.Qty : existing.OnHand,
                    existing is null ? 0m : existing.Reserved,
                    productCost.AvgCost,
                    productCost.Version,
                    existing is null ? 1 : existing.Version)),
                version: 1,
                correlationId: movement.CorrelationId,
                causationId: movement.MovementId,
                branchId: movement.BranchId.ToString(),
                ct);

            await _outbox.EnqueueAsync(
                "ProductCostState",
                JsonSerializer.Serialize(new ProductCostStateV1(
                    movement.ProductId,
                    movement.WarehouseId,
                    movement.BranchId,
                    productCost.AvgCost,
                    productCost.QtyOnHand,
                    productCost.Version)),
                version: 1,
                correlationId: movement.CorrelationId,
                causationId: movement.MovementId,
                branchId: movement.BranchId.ToString(),
                ct);

            await _outbox.EnqueueAsync(
                "StockMovementPosted",
                JsonSerializer.Serialize(new StockMovementPostedV1(
                    movement.MovementId,
                    movement.ProductId,
                    movement.WarehouseId,
                    movement.LocationId,
                    movement.BranchId,
                    movement.MovementType,
                    movement.Qty,
                    movement.UnitCost,
                    movement.CreatedAt,
                    movement.SourceDocumentType,
                    movement.SourceDocumentId,
                    movement.CorrelationId)),
                version: 1,
                correlationId: movement.CorrelationId,
                causationId: movement.MovementId,
                branchId: movement.BranchId.ToString(),
                ct);
        }
    }

    private async Task<ProductCost> GetOrCreateProductCostAsync(StockMovement movement, CancellationToken ct)
    {
        // Pessimistic lock on ProductCost row (UPDLOCK, ROWLOCK, HOLDLOCK) via raw SQL.
        // Serializes concurrent WAC updates for the same (ProductId, WarehouseId) bucket,
        // even when movements originate from different locations.
        ProductCost? productCost = await _db.ProductCosts
            .FromSqlInterpolated($"SELECT * FROM inventory.ProductCost WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE ProductId = {movement.ProductId} AND WarehouseId = {movement.WarehouseId}")
            .AsTracking()
            .FirstOrDefaultAsync(ct);

        if (productCost is null)
        {
            if (movement.MovementType == StockMovement.MovementTypes.Issue
                || movement.MovementType == StockMovement.MovementTypes.TransferOut
                || movement.MovementType == StockMovement.MovementTypes.AdjustmentOut)
            {
                throw new InvalidOperationException($"No ProductCost exists for ProductId {movement.ProductId} and WarehouseId {movement.WarehouseId}; cannot issue/transfer out (WAC-04, WAC-08).");
            }

            productCost = new ProductCost
            {
                ProductId = movement.ProductId,
                WarehouseId = movement.WarehouseId,
                AvgCost = 0m,
                QtyOnHand = 0m,
                CreatedAt = movement.CreatedAt,
                UpdatedAt = movement.CreatedAt,
                Version = 1,
            };
            _db.ProductCosts.Add(productCost);
        }

        return productCost;
    }

    private void ApplyWacLogic(StockMovement movement, ProductCost productCost)
    {
        decimal absQty = Math.Abs(movement.Qty);

        switch (movement.MovementType)
        {
            case StockMovement.MovementTypes.Receipt:
                productCost.ApplyReceipt(absQty, movement.UnitCost);
                break;

            case StockMovement.MovementTypes.OpeningBalance:
                productCost.ApplyOpeningBalance(absQty, movement.UnitCost);
                break;

            case StockMovement.MovementTypes.AdjustmentIn:
                productCost.ApplyReceipt(absQty, movement.UnitCost);
                break;

            case StockMovement.MovementTypes.TransferIn:
                productCost.ApplyTransferIn(absQty, movement.UnitCost);
                break;

            case StockMovement.MovementTypes.Issue:
            case StockMovement.MovementTypes.AdjustmentOut:
                decimal costUsed = productCost.ApplyIssue(absQty);
                movement.UnitCost = costUsed;
                break;

            case StockMovement.MovementTypes.TransferOut:
                decimal transferCostUsed = productCost.ApplyTransferOut(absQty);
                movement.UnitCost = transferCostUsed;
                break;

            default:
                throw new InvalidOperationException($"Unknown movement type: {movement.MovementType}");
        }
    }

    private static bool IsPrimaryKeyViolation(DbUpdateException ex)
    {
        if (ex.InnerException is Microsoft.Data.SqlClient.SqlException sqlEx)
        {
            return sqlEx.Number == 2627 || sqlEx.Number == 2601;
        }
        return false;
    }
}
