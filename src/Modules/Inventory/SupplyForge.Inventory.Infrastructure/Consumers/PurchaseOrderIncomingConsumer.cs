using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Integrations.Infrastructure.Outbox;
using SupplyForge.Inventory.Contracts.Incoming;
using SupplyForge.Inventory.Domain;
using SupplyForge.Inventory.Infrastructure.Data;

namespace SupplyForge.Inventory.Infrastructure.Consumers;

/// <summary>
/// Maintains the idempotent incoming projection (INV-063) from Procurement PO
/// outbox events. Opens rows on Send, clears on Cancel, adjusts the expected
/// date on revision. Idempotent: a re-delivery upserts/updates the existing row
/// instead of duplicating; the dispatcher additionally dedupes by outbox row id.
/// Runs outside a transaction (MOD-TXN-02); each handler commits its own writes.
/// </summary>
public sealed class PurchaseOrderSentConsumer : IOutboxConsumer
{
    public string EventType => "PurchaseOrderSent";

    private readonly InventoryDbContext _db;

    public PurchaseOrderSentConsumer(InventoryDbContext db)
    {
        _db = db;
    }

    public async Task HandleAsync(OutboxEventEnvelope envelope, CancellationToken cancellationToken = default)
    {
        // Defensive: the dispatcher may reuse a scope across messages; drop any
        // tracked entities so a prior event can never serve stale data.
        _db.ChangeTracker.Clear();

        var payload = JsonSerializer.Deserialize<PurchaseOrderSentV1>(envelope.Payload, JsonOptions)
            ?? throw new InvalidOperationException("Unable to deserialize PurchaseOrderSent payload.");

        foreach (var line in payload.Lines)
        {
            var openQty = line.OrderedQty - line.ReceivedQty;
            if (openQty <= 0)
            {
                continue;
            }

            var existing = await _db.IncomingProjections
                .FirstOrDefaultAsync(
                    p => p.ExpectedDeliveryId == payload.PoId
                         && p.ProductId == line.ProductId
                         && p.WarehouseId == line.DestinationWarehouseId,
                    cancellationToken);

            if (existing is null)
            {
                _db.IncomingProjections.Add(new IncomingProjection
                {
                    IncomingProjectionId = Guid.NewGuid(),
                    ExpectedDeliveryId = payload.PoId,
                    ProductId = line.ProductId,
                    WarehouseId = line.DestinationWarehouseId,
                    ExpectedQty = openQty,
                    ExpectedDate = payload.ExpectedDate,
                    CreatedAt = DateTimeOffset.UtcNow,
                });
            }
            else
            {
                existing.ExpectedQty = openQty;
                existing.ExpectedDate = payload.ExpectedDate;
                existing.UpdatedAt = DateTimeOffset.UtcNow;
            }
        }

        await _db.SaveChangesAsync(cancellationToken);
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
}

/// <summary>
/// Clears the incoming projection for a cancelled PO (INV-063). Idempotent:
/// deleting a non-existent PO is a no-op.
/// </summary>
public sealed class PurchaseOrderCancelledConsumer : IOutboxConsumer
{
    public string EventType => "PurchaseOrderCancelled";

    private readonly InventoryDbContext _db;

    public PurchaseOrderCancelledConsumer(InventoryDbContext db)
    {
        _db = db;
    }

    public async Task HandleAsync(OutboxEventEnvelope envelope, CancellationToken cancellationToken = default)
    {
        _db.ChangeTracker.Clear();

        var payload = JsonSerializer.Deserialize<PurchaseOrderCancelledV1>(envelope.Payload, JsonOptions)
            ?? throw new InvalidOperationException("Unable to deserialize PurchaseOrderCancelled payload.");

        await _db.IncomingProjections
            .Where(p => p.ExpectedDeliveryId == payload.PoId)
            .ExecuteDeleteAsync(cancellationToken);
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
}

/// <summary>
/// Adjusts the expected date on a PO's incoming rows after a revision (INV-063).
/// Idempotent: setting the same date twice is a no-op value-wise.
/// </summary>
public sealed class PurchaseOrderExpectedDateRevisedConsumer : IOutboxConsumer
{
    public string EventType => "PurchaseOrderExpectedDateRevised";

    private readonly InventoryDbContext _db;

    public PurchaseOrderExpectedDateRevisedConsumer(InventoryDbContext db)
    {
        _db = db;
    }

    public async Task HandleAsync(OutboxEventEnvelope envelope, CancellationToken cancellationToken = default)
    {
        _db.ChangeTracker.Clear();

        var payload = JsonSerializer.Deserialize<PurchaseOrderExpectedDateRevisedV1>(envelope.Payload, JsonOptions)
            ?? throw new InvalidOperationException("Unable to deserialize PurchaseOrderExpectedDateRevised payload.");

        await _db.IncomingProjections
            .Where(p => p.ExpectedDeliveryId == payload.PoId)
            .ExecuteUpdateAsync(
                s => s.SetProperty(p => p.ExpectedDate, payload.NewExpectedDate)
                     .SetProperty(p => p.UpdatedAt, (DateTimeOffset?)DateTimeOffset.UtcNow),
                cancellationToken);
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
}