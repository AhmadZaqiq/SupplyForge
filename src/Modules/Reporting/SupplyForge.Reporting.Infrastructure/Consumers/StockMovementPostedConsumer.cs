using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Integrations.Infrastructure.Outbox;
using SupplyForge.Reporting.Contracts;
using SupplyForge.Reporting.Infrastructure.Data;

namespace SupplyForge.Reporting.Infrastructure.Consumers;

/// <summary>
/// Consumes StockMovementPostedV1 outbox events published by Inventory on every
/// committed StockMovement insert (M1). Appends to StockMovementHistory for
/// RPT-020 movement history; ordered by OccurredAt DESC, MovementId DESC.
/// Idempotent via InboxMessage dedupe on the dispatcher side.
/// </summary>
public sealed class StockMovementPostedConsumer : IOutboxConsumer
{
    private readonly ReportingDbContext _db;

    public string EventType => "StockMovementPosted";

    public StockMovementPostedConsumer(ReportingDbContext db)
    {
        _db = db;
    }

    public async Task HandleAsync(
        OutboxEventEnvelope envelope,
        CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.Deserialize<StockMovementPostedV1>(envelope.Payload)
            ?? throw new InvalidOperationException("Unable to deserialize StockMovementPosted payload.");

        _db.StockMovementHistories.Add(new Domain.StockMovementHistory
        {
            MovementId = payload.MovementId,
            ProductId = payload.ProductId,
            WarehouseId = payload.WarehouseId,
            LocationId = payload.LocationId,
            BranchId = payload.BranchId,
            MovementType = payload.MovementType,
            Qty = payload.Qty,
            UnitCost = payload.UnitCost,
            OccurredAt = payload.CreatedAt,
            SourceDocumentType = payload.SourceDocumentType,
            SourceDocumentId = payload.SourceDocumentId,
        });

        var meta = await _db.ReportMetadata
            .FirstOrDefaultAsync(x => x.ReportName == "StockMovementHistory", cancellationToken);
        if (meta is null)
        {
            _db.ReportMetadata.Add(new Domain.ReportMetadata
            {
                ReportName = "StockMovementHistory",
                LastUpdatedAt = DateTimeOffset.UtcNow,
            });
        }
        else
        {
            meta.LastUpdatedAt = DateTimeOffset.UtcNow;
        }

        await _db.SaveChangesAsync(cancellationToken);
    }
}
