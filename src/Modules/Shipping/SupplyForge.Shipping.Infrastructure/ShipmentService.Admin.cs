using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shipping.Domain;

namespace SupplyForge.Shipping.Infrastructure;

/// <summary>
/// Shipment administration commands: shipping costs (SHP-013), the carrier
/// status mapping table (SHP-022) and overdue exception detection (SHP-023).
/// Agent defaults (owner review): a null cost leaves the stored value
/// unchanged (partial update); costs must have at most 2 decimal places
/// (TD-1) and are rejected rather than silently rounded; SHP-023 flags
/// Exception when the expected delivery date has passed, or when an
/// in-carrier-hands shipment (PickedUp…OutForDelivery) has had no tracking
/// update for over 7 days — state-transition idempotent (a flagged shipment
/// is never re-flagged), no background worker in P1.
/// </summary>
public sealed partial class ShipmentService
{
    /// <summary>SHP-023: no-update window for in-transit shipments (agent default).</summary>
    private static readonly TimeSpan NoUpdateWindow = TimeSpan.FromDays(7);

    /// <summary>
    /// SHP-013: records estimated/actual shipping cost and whether it bills
    /// the customer (true) or is expensed (false). Null cost leaves the stored
    /// value unchanged. Shipping cost never changes stock value. Idempotent by key.
    /// </summary>
    public async Task SetShippingCostAsync(
        Guid shipmentId,
        decimal? estimatedCost,
        decimal? actualCost,
        bool billToCustomer,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        ValidateCost(estimatedCost, nameof(estimatedCost));
        ValidateCost(actualCost, nameof(actualCost));
        RequireKey(idempotencyKey);

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);
        string key = BuildKey($"cost:{shipmentId}", idempotencyKey);
        string hash = Hash($"{estimatedCost?.ToString() ?? "-"}|{actualCost?.ToString() ?? "-"}|{billToCustomer}");
        if (await ClaimAsync(key, hash, session, ct) == ClaimOutcome.Replay)
        {
            return;
        }

        var shipment = await LoadShipmentAsync(shipmentId, ct);
        if (shipment.Status == ShipmentStatus.Cancelled)
        {
            throw new InvalidOperationException(
                "Shipping cost cannot be recorded on a cancelled shipment (SHP-013).");
        }

        if (estimatedCost.HasValue)
        {
            shipment.EstimatedCost = estimatedCost;
        }
        if (actualCost.HasValue)
        {
            shipment.ActualCost = actualCost;
        }
        shipment.BillToCustomer = billToCustomer;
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
        await AuditAsync("ShipmentCostSet", shipment, $"billToCustomer:{billToCustomer}", ct);
        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    /// <summary>
    /// SHP-022: creates or updates one carrier-specific → common status
    /// mapping. Carrier code "*" is the global fallback. Idempotent by key.
    /// Returns the mapping id.
    /// </summary>
    public async Task<Guid> UpsertCarrierStatusMappingAsync(
        string carrierCode,
        string carrierStatusCode,
        ShipmentStatus commonStatus,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(carrierCode) || carrierCode.Trim().Length > 50)
        {
            throw new ArgumentException("Carrier code is required (max 50 chars) (SHP-022).", nameof(carrierCode));
        }
        if (string.IsNullOrWhiteSpace(carrierStatusCode) || carrierStatusCode.Trim().Length > 100)
        {
            throw new ArgumentException("Carrier status code is required (max 100 chars) (SHP-022).", nameof(carrierStatusCode));
        }
        if (!Enum.IsDefined(commonStatus))
        {
            throw new ArgumentException($"Unknown shipment status '{commonStatus}' (SHP-022).", nameof(commonStatus));
        }
        RequireKey(idempotencyKey);
        carrierCode = carrierCode.Trim();
        carrierStatusCode = carrierStatusCode.Trim();

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);
        string key = BuildKey($"mapping:{carrierCode}:{carrierStatusCode}", idempotencyKey);
        string hash = Hash(commonStatus.ToString());
        if (await ClaimAsync(key, hash, session, ct) == ClaimOutcome.Replay)
        {
            // Resolve the id the original call created/updated.
            var replayed = await _db.CarrierStatusMappings
                .AsNoTracking()
                .FirstOrDefaultAsync(
                    m => m.CarrierCode == carrierCode && m.CarrierStatusCode == carrierStatusCode, ct);
            return replayed?.Id ?? Guid.Empty;
        }

        var now = _clock.GetUtcNow();
        var mapping = await _db.CarrierStatusMappings.FirstOrDefaultAsync(
            m => m.CarrierCode == carrierCode && m.CarrierStatusCode == carrierStatusCode, ct);
        if (mapping is null)
        {
            mapping = new CarrierStatusMapping
            {
                Id = Guid.NewGuid(),
                CarrierCode = carrierCode,
                CarrierStatusCode = carrierStatusCode,
                CommonStatus = commonStatus,
                CreatedAt = now,
                UpdatedAt = now,
            };
            _db.CarrierStatusMappings.Add(mapping);
        }
        else
        {
            mapping.CommonStatus = commonStatus;
            mapping.UpdatedAt = now;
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
                $"Carrier status mapping {mapping.Id} was modified concurrently; rejected (concurrency conflict).", ex);
        }
        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "CarrierStatusMappingUpserted",
            entityType: "CarrierStatusMapping",
            entityId: mapping.Id.ToString(),
            branchId: null,
            detailsJson: $"{carrierCode}:{carrierStatusCode}->{commonStatus}",
            ct);
        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
        return mapping.Id;
    }

    /// <summary>
    /// SHP-023: flags overdue shipments Exception — expected delivery date
    /// passed, or (PickedUp…OutForDelivery) no tracking update beyond the
    /// 7-day window. Each flag writes an audit row and enqueues a
    /// <c>ShipmentException</c> outbox event when an outbox writer is bound.
    /// State-transition idempotent: already-flagged and terminal shipments are
    /// skipped. Returns the number flagged. Scope: the caller's branch scope
    /// (system scope sweeps all branches).
    /// </summary>
    public async Task<int> DetectOverdueExceptionsAsync(
        DateTimeOffset? asOf = null,
        CancellationToken ct = default)
    {
        var now = asOf ?? _clock.GetUtcNow();

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        var candidates = await _db.Shipments
            .Where(s => s.Status != ShipmentStatus.Delivered &&
                        s.Status != ShipmentStatus.Returned &&
                        s.Status != ShipmentStatus.Cancelled &&
                        s.Status != ShipmentStatus.Exception)
            .ToListAsync(ct);

        var flagged = 0;
        foreach (var shipment in candidates)
        {
            string? reason = null;
            if (shipment.ExpectedDeliveryDate.HasValue && shipment.ExpectedDeliveryDate.Value < now)
            {
                reason = $"Expected delivery date {shipment.ExpectedDeliveryDate.Value:O} has passed.";
            }
            else if (shipment.Status is ShipmentStatus.PickedUp
                     or ShipmentStatus.InTransit
                     or ShipmentStatus.OutForDelivery)
            {
                var lastUpdate = await _db.TrackingEvents
                    .Where(e => e.ShipmentId == shipment.Id)
                    .Select(e => (DateTimeOffset?)e.OccurredAt)
                    .OrderByDescending(e => e)
                    .FirstOrDefaultAsync(ct) ?? shipment.DispatchedAt;
                if (now - lastUpdate > NoUpdateWindow)
                {
                    reason = $"No tracking update since {lastUpdate:O} (beyond 7-day window).";
                }
            }

            if (reason is null)
            {
                continue;
            }

            shipment.Status = ShipmentStatus.Exception;
            shipment.ExceptionReason = reason;
            shipment.UpdatedAt = now;
            flagged++;

            await AuditAsync("ShipmentException", shipment, reason, ct);

            if (_outbox is not null)
            {
                var payload = JsonSerializer.Serialize(new
                {
                    shipment.Id,
                    shipment.SalesOrderId,
                    shipment.BranchId,
                    Reason = reason,
                    DetectedAt = now,
                });
                await _outbox.EnqueueAsync(
                    "ShipmentException",
                    payload,
                    version: 1,
                    correlationId: shipment.Id.ToString(),
                    causationId: null,
                    branchId: shipment.BranchId.ToString(),
                    ct);
            }
        }

        if (flagged > 0)
        {
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException ex)
            {
                await session.RollbackAsync(ct);
                throw new ConcurrencyConflictException(
                    "Overdue exception detection failed due to a concurrent modification; retry.", ex);
            }
        }

        await session.CommitAsync(ct);
        return flagged;
    }

    private static void ValidateCost(decimal? cost, string paramName)
    {
        if (!cost.HasValue)
        {
            return;
        }
        if (cost.Value < 0)
        {
            throw new ArgumentException("Shipping cost cannot be negative (SHP-013).", paramName);
        }
        if (decimal.Round(cost.Value, 2) != cost.Value)
        {
            throw new ArgumentException("Shipping cost allows at most 2 decimal places (SHP-013/TD-1).", paramName);
        }
    }
}
