using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Sales.Contracts;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shipping.Domain;

namespace SupplyForge.Shipping.Infrastructure;

/// <summary>
/// Shipment lifecycle commands (SHP-011 manual tracking, SHP-014 statuses,
/// SHP-020/021 tracking events, SHP-022 mapping, SHP-030/031 delivery
/// confirmation, SHP-032 failed delivery). Agent defaults (owner review):
/// Delivered is reachable only through <see cref="ConfirmDeliveryAsync"/>
/// with proof — a tracking event mapping to Delivered is rejected in P1
/// manual mode; out-of-order events are recorded on the timeline without
/// regressing the status; events are idempotent by their natural tuple
/// (ShipmentId, OccurredAt, CarrierCode, CarrierStatusCode); no new events
/// are accepted on terminal shipments.
/// </summary>
public sealed partial class ShipmentService
{
    /// <summary>
    /// SHP-011: sets (or corrects) the tracking number entered by hand, and
    /// optionally the expected delivery date used by SHP-023 overdue
    /// detection. Idempotent by key.
    /// </summary>
    public async Task SetTrackingNumberAsync(
        Guid shipmentId,
        string trackingNumber,
        DateTimeOffset? expectedDeliveryDate,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(trackingNumber) || trackingNumber.Trim().Length > 100)
        {
            throw new ArgumentException("Tracking number is required (max 100 chars) (SHP-011).", nameof(trackingNumber));
        }
        RequireKey(idempotencyKey);

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);
        string key = BuildKey($"tracking:{shipmentId}", idempotencyKey);
        string hash = Hash($"{trackingNumber.Trim()}|{expectedDeliveryDate?.ToString("O") ?? "-"}");
        if (await ClaimAsync(key, hash, session, ct) == ClaimOutcome.Replay)
        {
            return;
        }

        var shipment = await LoadShipmentAsync(shipmentId, ct);
        if (IsTerminal(shipment.Status))
        {
            throw new InvalidOperationException(
                $"Tracking number cannot be changed on a {shipment.Status} shipment (SHP-011).");
        }

        shipment.TrackingNumber = trackingNumber.Trim();
        if (expectedDeliveryDate.HasValue)
        {
            shipment.ExpectedDeliveryDate = expectedDeliveryDate;
        }
        shipment.UpdatedAt = _clock.GetUtcNow();
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            await session.RollbackAsync(ct);
            await _idempotency.ReleaseAsync(key, ct);
            throw new ConcurrencyConflictException(
                $"Shipment {shipmentId} was modified concurrently; rejected (concurrency conflict).", ex);
        }
        await AuditAsync("ShipmentTrackingSet", shipment, shipment.TrackingNumber, ct);
        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Records one manual carrier tracking event (SHP-020/021) and applies the
    /// common status from the mapping table (SHP-022). Duplicate tuples return
    /// the existing event; out-of-order older events append to the timeline
    /// without regressing the shipment status. Returns the event id.
    /// </summary>
    public async Task<Guid> RecordTrackingEventAsync(
        Guid shipmentId,
        DateTimeOffset occurredAt,
        string? location,
        string carrierCode,
        string carrierStatusCode,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(carrierCode) || carrierCode.Trim().Length > 50)
        {
            throw new ArgumentException("Carrier code is required (max 50 chars) (SHP-020).", nameof(carrierCode));
        }
        if (string.IsNullOrWhiteSpace(carrierStatusCode) || carrierStatusCode.Trim().Length > 100)
        {
            throw new ArgumentException("Carrier status code is required (max 100 chars) (SHP-020).", nameof(carrierStatusCode));
        }
        carrierCode = carrierCode.Trim();
        carrierStatusCode = carrierStatusCode.Trim();

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        var shipment = await LoadShipmentAsync(shipmentId, ct);

        // SHP-021: duplicates are idempotent by natural tuple — checked
        // before the terminal guard so a late duplicate of an already
        // recorded event stays a no-op.
        var existingEventId = await _db.TrackingEvents
            .Where(e => e.ShipmentId == shipmentId &&
                        e.OccurredAt == occurredAt &&
                        e.CarrierCode == carrierCode &&
                        e.CarrierStatusCode == carrierStatusCode)
            .Select(e => e.Id)
            .FirstOrDefaultAsync(ct);
        if (existingEventId != Guid.Empty)
        {
            await session.CommitAsync(ct);
            return existingEventId;
        }

        if (IsTerminal(shipment.Status))
        {
            throw new InvalidOperationException(
                $"Tracking events cannot be recorded on a {shipment.Status} shipment (SHP-020).");
        }

        var mapped = await ResolveMappedStatusAsync(carrierCode, carrierStatusCode, ct);
        ApplyMappedStatus(shipment, mapped, carrierStatusCode);
        shipment.UpdatedAt = _clock.GetUtcNow();

        var trackingEvent = new TrackingEvent
        {
            Id = Guid.NewGuid(),
            ShipmentId = shipmentId,
            BranchId = shipment.BranchId,
            OccurredAt = occurredAt,
            Location = Normalize(location),
            CarrierCode = carrierCode,
            CarrierStatusCode = carrierStatusCode,
            MappedStatus = mapped,
            CreatedAt = _clock.GetUtcNow(),
        };
        _db.TrackingEvents.Add(trackingEvent);

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            await session.RollbackAsync(ct);
            throw new ConcurrencyConflictException(
                $"Shipment {shipmentId} was modified concurrently; rejected (concurrency conflict).", ex);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // Concurrent duplicate delivery won the tuple unique index.
            _db.ChangeTracker.Clear();
            var winnerId = await _db.TrackingEvents
                .Where(e => e.ShipmentId == shipmentId &&
                            e.OccurredAt == occurredAt &&
                            e.CarrierCode == carrierCode &&
                            e.CarrierStatusCode == carrierStatusCode)
                .Select(e => e.Id)
                .FirstOrDefaultAsync(ct);
            if (winnerId == Guid.Empty)
            {
                throw;
            }

            await session.CommitAsync(ct);
            return winnerId;
        }

        await AuditAsync(
            "TrackingEventRecorded", shipment,
            $"{carrierCode}:{carrierStatusCode}->{mapped}", ct);
        await session.CommitAsync(ct);
        return trackingEvent.Id;
    }

    /// <summary>
    /// SHP-030: confirms delivery manually with proof (recipient name, time,
    /// reference — all required; no Delivered without evidence). SHP-031: when
    /// every non-cancelled shipment of the Sales Order is delivered, the order
    /// advances Shipped → Delivered through the Sales contract. Idempotent by key.
    /// </summary>
    public async Task ConfirmDeliveryAsync(
        Guid shipmentId,
        string proofName,
        DateTimeOffset deliveredAt,
        string proofReference,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(proofName) || proofName.Trim().Length > 200)
        {
            throw new ArgumentException("Delivery proof name is required (max 200 chars) (SHP-030).", nameof(proofName));
        }
        if (string.IsNullOrWhiteSpace(proofReference) || proofReference.Trim().Length > 200)
        {
            throw new ArgumentException("Delivery proof reference is required (max 200 chars) (SHP-030).", nameof(proofReference));
        }
        RequireKey(idempotencyKey);
        proofName = proofName.Trim();
        proofReference = proofReference.Trim();

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);
        string key = BuildKey($"deliver:{shipmentId}", idempotencyKey);
        string hash = Hash($"{proofName}|{deliveredAt:O}|{proofReference}");
        if (await ClaimAsync(key, hash, session, ct) == ClaimOutcome.Replay)
        {
            return;
        }

        var shipment = await LoadShipmentAsync(shipmentId, ct);
        if (shipment.Status == ShipmentStatus.Delivered)
        {
            // Different key, already delivered: only an identical proof is a
            // replay — anything else conflicts with the recorded evidence.
            if (shipment.DeliveryProofName == proofName &&
                shipment.DeliveredAt == deliveredAt &&
                shipment.DeliveryProofReference == proofReference)
            {
                await _idempotency.CompleteAsync(key, null, ct);
                await session.CommitAsync(ct);
                return;
            }

            throw new InvalidOperationException(
                "Shipment is already delivered with different proof (SHP-030).");
        }
        if (shipment.Status is ShipmentStatus.Returned or ShipmentStatus.Cancelled)
        {
            throw new InvalidOperationException(
                $"A {shipment.Status} shipment cannot be delivered (SHP-030).");
        }
        if (deliveredAt < shipment.DispatchedAt)
        {
            throw new ArgumentException(
                "Delivery time cannot precede the dispatch time (SHP-030).", nameof(deliveredAt));
        }

        shipment.Status = ShipmentStatus.Delivered;
        shipment.DeliveredAt = deliveredAt;
        shipment.DeliveryProofName = proofName;
        shipment.DeliveryProofReference = proofReference;
        shipment.DeliveryFailureReason = null;
        shipment.NextRetryDate = null;
        shipment.ExceptionReason = null;
        shipment.UpdatedAt = _clock.GetUtcNow();
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            await session.RollbackAsync(ct);
            await _idempotency.ReleaseAsync(key, ct);
            throw new ConcurrencyConflictException(
                $"Shipment {shipmentId} was modified concurrently; rejected (concurrency conflict).", ex);
        }
        await AuditAsync("ShipmentDelivered", shipment, proofReference, ct);

        await AdvanceSalesOrderDeliveredIfAllDeliveredAsync(shipment, ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    /// <summary>
    /// SHP-032: records a failed delivery attempt — a reason plus either a
    /// retry date (status DeliveryFailed, resumable) or an explicit return
    /// (status Returned, terminal). Idempotent by key.
    /// </summary>
    public async Task RecordDeliveryFailureAsync(
        Guid shipmentId,
        string reason,
        DateTimeOffset? retryDate,
        bool markedReturned,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length > 500)
        {
            throw new ArgumentException("Failure reason is required (max 500 chars) (SHP-032).", nameof(reason));
        }
        if (markedReturned && retryDate.HasValue)
        {
            throw new ArgumentException(
                "A returned shipment cannot also carry a retry date (SHP-032).", nameof(retryDate));
        }
        if (!markedReturned && !retryDate.HasValue)
        {
            throw new ArgumentException(
                "Failed delivery requires a retry date or an explicit return (SHP-032).", nameof(retryDate));
        }
        RequireKey(idempotencyKey);
        reason = reason.Trim();

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);
        string key = BuildKey($"fail:{shipmentId}", idempotencyKey);
        string hash = Hash($"{reason}|{retryDate?.ToString("O") ?? "-"}|{markedReturned}");
        if (await ClaimAsync(key, hash, session, ct) == ClaimOutcome.Replay)
        {
            return;
        }

        var shipment = await LoadShipmentAsync(shipmentId, ct);
        if (shipment.Status is not (ShipmentStatus.InTransit
                or ShipmentStatus.OutForDelivery
                or ShipmentStatus.DeliveryFailed
                or ShipmentStatus.Exception))
        {
            throw new InvalidOperationException(
                $"Delivery failure can only be recorded in transit (current status {shipment.Status}) (SHP-032).");
        }

        shipment.DeliveryFailureReason = reason;
        shipment.ExceptionReason = null;
        if (markedReturned)
        {
            shipment.Status = ShipmentStatus.Returned;
            shipment.NextRetryDate = null;
        }
        else
        {
            shipment.Status = ShipmentStatus.DeliveryFailed;
            shipment.NextRetryDate = retryDate;
        }
        shipment.UpdatedAt = _clock.GetUtcNow();
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            await session.RollbackAsync(ct);
            await _idempotency.ReleaseAsync(key, ct);
            throw new ConcurrencyConflictException(
                $"Shipment {shipmentId} was modified concurrently; rejected (concurrency conflict).", ex);
        }
        await AuditAsync(
            markedReturned ? "ShipmentReturned" : "ShipmentDeliveryFailed", shipment, reason, ct);
        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Cancels a shipment before pickup (business rule: no cancel after
    /// pickup). Agent default: an Exception-flagged shipment must resume via a
    /// tracking event before it can be cancelled, because its rank is not
    /// visible. Idempotent by key.
    /// </summary>
    public async Task CancelShipmentAsync(
        Guid shipmentId,
        string? reason,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        RequireKey(idempotencyKey);

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);
        string key = BuildKey($"cancel:{shipmentId}", idempotencyKey);
        string hash = Hash(Normalize(reason) ?? "-");
        if (await ClaimAsync(key, hash, session, ct) == ClaimOutcome.Replay)
        {
            return;
        }

        var shipment = await LoadShipmentAsync(shipmentId, ct);
        if (shipment.Status == ShipmentStatus.Cancelled)
        {
            await _idempotency.CompleteAsync(key, null, ct);
            await session.CommitAsync(ct);
            return;
        }
        if (shipment.Status == ShipmentStatus.Exception)
        {
            throw new InvalidOperationException(
                "An exception-flagged shipment must resume transit before it can be cancelled (SHP-014).");
        }
        if (IsTerminal(shipment.Status) || ForwardRank(shipment.Status) > ForwardRank(ShipmentStatus.LabelReady))
        {
            throw new InvalidOperationException(
                $"Shipment cannot be cancelled from status {shipment.Status} — no cancel after pickup (SHP-014).");
        }

        shipment.Status = ShipmentStatus.Cancelled;
        shipment.CancelReason = Normalize(reason);
        shipment.UpdatedAt = _clock.GetUtcNow();
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            await session.RollbackAsync(ct);
            await _idempotency.ReleaseAsync(key, ct);
            throw new ConcurrencyConflictException(
                $"Shipment {shipmentId} was modified concurrently; rejected (concurrency conflict).", ex);
        }
        await AuditAsync("ShipmentCancelled", shipment, shipment.CancelReason, ct);
        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    private async Task<Shipment> LoadShipmentAsync(Guid shipmentId, CancellationToken ct)
    {
        var shipment = await _db.Shipments.FirstOrDefaultAsync(s => s.Id == shipmentId, ct);
        if (shipment is null)
        {
            throw new BranchNotFoundException(
                $"Shipment {shipmentId} was not found in the caller's branch scope (BRN-012).");
        }

        _branchGuard.RequireAccess(shipment.BranchId);
        return shipment;
    }

    private async Task<ShipmentStatus> ResolveMappedStatusAsync(
        string carrierCode, string carrierStatusCode, CancellationToken ct)
    {
        var exact = await _db.CarrierStatusMappings
            .AsNoTracking()
            .FirstOrDefaultAsync(
                m => m.CarrierCode == carrierCode && m.CarrierStatusCode == carrierStatusCode, ct);
        if (exact is not null)
        {
            return exact.CommonStatus;
        }

        var global = await _db.CarrierStatusMappings
            .AsNoTracking()
            .FirstOrDefaultAsync(
                m => m.CarrierCode == "*" && m.CarrierStatusCode == carrierStatusCode, ct);
        if (global is not null)
        {
            return global.CommonStatus;
        }

        throw new InvalidOperationException(
            $"No carrier status mapping for carrier '{carrierCode}' status '{carrierStatusCode}' (SHP-022).");
    }

    private static void ApplyMappedStatus(Shipment shipment, ShipmentStatus mapped, string carrierStatusCode)
    {
        switch (mapped)
        {
            case ShipmentStatus.Delivered:
                throw new InvalidOperationException(
                    "Delivery must be confirmed with proof (SHP-030); a tracking event cannot mark a shipment Delivered in P1 manual mode.");
            case ShipmentStatus.Cancelled:
                throw new InvalidOperationException(
                    "A tracking event cannot cancel a shipment; use cancel before pickup (SHP-014).");
            case ShipmentStatus.Exception:
                shipment.Status = ShipmentStatus.Exception;
                shipment.ExceptionReason = $"Carrier status '{carrierStatusCode}'.";
                break;
            case ShipmentStatus.DeliveryFailed:
                shipment.Status = ShipmentStatus.DeliveryFailed;
                break;
            case ShipmentStatus.Returned:
                shipment.Status = ShipmentStatus.Returned;
                shipment.NextRetryDate = null;
                break;
            case ShipmentStatus.Created:
                // A carrier "created" scan never moves a shipment backwards.
                break;
            default:
                if (shipment.Status == ShipmentStatus.Exception)
                {
                    shipment.Status = mapped;
                    shipment.ExceptionReason = null;
                }
                else if (shipment.Status == ShipmentStatus.DeliveryFailed &&
                         mapped is ShipmentStatus.InTransit or ShipmentStatus.OutForDelivery)
                {
                    shipment.Status = mapped;
                    shipment.DeliveryFailureReason = null;
                    shipment.NextRetryDate = null;
                }
                else if (ForwardRank(mapped) > ForwardRank(shipment.Status))
                {
                    shipment.Status = mapped;
                }
                // else out-of-order/duplicate-rank event: timeline only (SHP-021).
                break;
        }
    }

    private async Task AdvanceSalesOrderDeliveredIfAllDeliveredAsync(Shipment shipment, CancellationToken ct)
    {
        if (_salesStatus is null || _salesQuery is null)
        {
            return;
        }

        var statuses = await _db.Shipments
            .AsNoTracking()
            .Where(s => s.SalesOrderId == shipment.SalesOrderId &&
                        s.Status != ShipmentStatus.Cancelled)
            .Select(s => s.Status)
            .ToListAsync(ct);
        if (statuses.Count == 0 || statuses.Any(s => s != ShipmentStatus.Delivered))
        {
            return;
        }

        var summary = await _salesQuery.GetSalesOrderAsync(shipment.SalesOrderId, ct);
        if (summary is null || summary.Status != SalesOrderStatusCodes.Shipped)
        {
            return;
        }

        await _salesStatus.AdvanceFulfillmentStatusAsync(
            shipment.SalesOrderId,
            SalesOrderStatusCodes.Delivered,
            $"delivered:{shipment.Id}",
            ct);
    }

    private static int ForwardRank(ShipmentStatus status) => status switch
    {
        ShipmentStatus.Created => 0,
        ShipmentStatus.LabelReady => 1,
        ShipmentStatus.PickedUp => 2,
        ShipmentStatus.InTransit => 3,
        ShipmentStatus.OutForDelivery => 4,
        ShipmentStatus.Delivered => 5,
        _ => -1,
    };

    private static bool IsTerminal(ShipmentStatus status) =>
        status is ShipmentStatus.Delivered or ShipmentStatus.Returned or ShipmentStatus.Cancelled;

    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is SqlException sql &&
        (sql.Number == 2627 || sql.Number == 2601);

    private static void RequireKey(string idempotencyKey)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new ArgumentException("Idempotency key is required.", nameof(idempotencyKey));
        }
    }

    private enum ClaimOutcome
    {
        Claimed,
        Replay,
    }

    private async Task<ClaimOutcome> ClaimAsync(
        string key, string hash, IDbSession session, CancellationToken ct)
    {
        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return ClaimOutcome.Replay;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException(
                    "A concurrent request is already processing this command (IDEM-05).");
            default:
                return ClaimOutcome.Claimed;
        }
    }

    private Task AuditAsync(string action, Shipment shipment, string? details, CancellationToken ct) =>
        _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: action,
            entityType: "Shipment",
            entityId: shipment.Id.ToString(),
            branchId: shipment.BranchId.ToString(),
            detailsJson: details,
            ct);
}
