using System.Globalization;
using Microsoft.EntityFrameworkCore;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shipping.Domain;

namespace SupplyForge.Shipping.Infrastructure;

/// <summary>
/// SHP-010: shipment creation from a Fulfillment dispatch. Runs post-commit
/// off the <c>ShipmentDispatched</c> outbox event (TD-10): the producer
/// transaction already committed, so a failure here never rolls back stock —
/// the dispatcher retries (OUT-03) and a permanently conflicting payload
/// dead-letters instead of corrupting state.
/// </summary>
public sealed partial class ShipmentService
{
    /// <summary>Supported <c>ShipmentDispatched</c> payload version.</summary>
    public const int SupportedDispatchPayloadVersion = 1;

    /// <summary>
    /// Creates the shipment for one dispatch (SHP-010). Idempotent by
    /// DispatchId: an identical replay returns the existing shipment
    /// (IDEM-03); a conflicting payload for the same DispatchId is rejected
    /// (IDEM-04); an unsupported payload version is rejected as poison.
    /// Returns the shipment id.
    /// </summary>
    public async Task<Guid> CreateFromDispatchAsync(
        ShipmentDispatchCommand command,
        CancellationToken ct = default)
    {
        if (command.Version != SupportedDispatchPayloadVersion)
        {
            throw new InvalidOperationException(
                $"Unsupported ShipmentDispatched payload version {command.Version} (SHP-010).");
        }

        ValidateDispatch(command);
        _branchGuard.RequireAccess(command.BranchId);

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey(
            $"create:{command.DispatchId}",
            command.DispatchId.ToString());
        string hash = ComputeDispatchHash(command);
        Guid shipmentId = DeriveId(key);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                {
                    var existing = await _db.Shipments
                        .FirstOrDefaultAsync(s => s.DispatchId == command.DispatchId, ct);
                    if (existing is null)
                    {
                        throw new InvalidOperationException(
                            "Idempotency replay found no shipment for the completed key (IDEM-03).");
                    }

                    await session.CommitAsync(ct);
                    return existing.Id;
                }
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException(
                    "Conflicting payload for the same DispatchId (SHP-010/IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException(
                    "A concurrent delivery is already processing this dispatch (IDEM-05).");
        }

        // Backstop beyond the idempotency claim: a shipment row for this
        // DispatchId already exists (e.g. claim store reset). Identical
        // payload completes as a replay; anything else is a conflict.
        var prior = await _db.Shipments
            .Include(s => s.Lines)
            .FirstOrDefaultAsync(s => s.DispatchId == command.DispatchId, ct);
        if (prior is not null)
        {
            if (!DispatchMatches(prior, command))
            {
                throw new InvalidOperationException(
                    "Conflicting payload for the same DispatchId (SHP-010).");
            }

            await _idempotency.CompleteAsync(key, null, ct);
            await session.CommitAsync(ct);
            return prior.Id;
        }

        var now = _clock.GetUtcNow();
        var shipment = new Shipment
        {
            Id = shipmentId,
            DispatchId = command.DispatchId,
            SalesOrderId = command.SalesOrderId,
            BranchId = command.BranchId,
            CustomerId = command.CustomerId,
            FulfillmentOrderId = command.FulfillmentOrderId,
            CarrierId = command.CarrierId,
            TrackingNumber = Normalize(command.TrackingNumber),
            Status = ShipmentStatus.Created,
            DispatchedAt = command.OccurredAt,
            CreatedAt = now,
            UpdatedAt = now,
            Lines = command.Lines
                .Select(l => new ShipmentLine
                {
                    Id = Guid.NewGuid(),
                    SalesOrderLineId = l.SalesOrderLineId,
                    ProductId = l.ProductId,
                    Qty = l.Qty,
                })
                .ToList(),
        };

        _db.Shipments.Add(shipment);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            await session.RollbackAsync(ct);
            await _idempotency.ReleaseAsync(key, ct);
            throw new InvalidOperationException(
                $"Shipment {shipmentId} was modified concurrently; rejected (concurrency conflict).", ex);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // Insert-or-get (Finance PART 0 pattern): a concurrent delivery
            // won the DispatchId unique index. Re-read the winner and apply
            // the same identical/conflicting rule instead of failing blind.
            _db.ChangeTracker.Clear();
            var winner = await _db.Shipments
                .Include(s => s.Lines)
                .FirstOrDefaultAsync(s => s.DispatchId == command.DispatchId, ct);
            if (winner is null || !DispatchMatches(winner, command))
            {
                throw new InvalidOperationException(
                    "Conflicting payload for the same DispatchId (SHP-010).", ex);
            }

            await _idempotency.CompleteAsync(key, null, ct);
            await session.CommitAsync(ct);
            return winner.Id;
        }

        await _audit.WriteAsync(
            actorType: "System",
            actorId: _currentUser.UserId?.ToString(),
            action: "ShipmentCreated",
            entityType: "Shipment",
            entityId: shipment.Id.ToString(),
            branchId: shipment.BranchId.ToString(),
            detailsJson: shipment.DispatchId.ToString(),
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
        return shipment.Id;
    }

    private static void ValidateDispatch(ShipmentDispatchCommand command)
    {
        if (command.DispatchId == Guid.Empty ||
            command.SalesOrderId == Guid.Empty ||
            command.BranchId == Guid.Empty ||
            command.CustomerId == Guid.Empty ||
            command.FulfillmentOrderId == Guid.Empty)
        {
            throw new InvalidOperationException(
                "ShipmentDispatched payload is missing a required id (SHP-010).");
        }

        if (command.Lines.Count == 0)
        {
            throw new InvalidOperationException(
                "ShipmentDispatched payload carries no lines (SHP-010).");
        }

        if (command.Lines.Any(l => l.Qty <= 0))
        {
            throw new InvalidOperationException(
                "ShipmentDispatched line quantities must be positive (SHP-010).");
        }

        if (Normalize(command.TrackingNumber)?.Length > 100)
        {
            throw new InvalidOperationException(
                "Tracking number exceeds 100 characters (SHP-011).");
        }
    }

    private static bool DispatchMatches(Shipment shipment, ShipmentDispatchCommand command) =>
        shipment.SalesOrderId == command.SalesOrderId &&
        shipment.BranchId == command.BranchId &&
        shipment.CustomerId == command.CustomerId &&
        shipment.FulfillmentOrderId == command.FulfillmentOrderId &&
        shipment.CarrierId == command.CarrierId &&
        shipment.TrackingNumber == Normalize(command.TrackingNumber) &&
        shipment.Lines.Count == command.Lines.Count &&
        command.Lines.All(l => shipment.Lines.Any(x =>
            x.SalesOrderLineId == l.SalesOrderLineId &&
            x.ProductId == l.ProductId &&
            x.Qty == l.Qty));

    private static string ComputeDispatchHash(ShipmentDispatchCommand command)
    {
        var lines = command.Lines
            .OrderBy(l => l.SalesOrderLineId)
            .Select(l => $"{l.SalesOrderLineId}:{l.ProductId}:{l.Qty.ToString(CultureInfo.InvariantCulture)}");
        var canonical = string.Join('|',
            command.DispatchId,
            command.SalesOrderId,
            command.BranchId,
            command.CustomerId,
            command.CarrierId?.ToString() ?? "-",
            Normalize(command.TrackingNumber) ?? "-",
            command.FulfillmentOrderId,
            string.Join(',', lines));
        return Hash(canonical);
    }
}

/// <summary>One dispatched line of the <c>ShipmentDispatched</c> v1 payload (SHP-010).</summary>
public sealed record ShipmentDispatchLine(Guid SalesOrderLineId, Guid ProductId, decimal Qty);

/// <summary>
/// The <c>ShipmentDispatched</c> v1 contract consumed by Shipping (SHP-010),
/// mapped from the outbox envelope by the Host consumer.
/// </summary>
public sealed record ShipmentDispatchCommand(
    int Version,
    Guid DispatchId,
    Guid SalesOrderId,
    Guid BranchId,
    Guid CustomerId,
    Guid FulfillmentOrderId,
    Guid? CarrierId,
    string? TrackingNumber,
    DateTimeOffset OccurredAt,
    IReadOnlyList<ShipmentDispatchLine> Lines);
