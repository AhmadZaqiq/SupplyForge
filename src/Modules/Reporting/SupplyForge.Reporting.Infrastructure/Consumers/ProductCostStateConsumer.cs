using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Integrations.Infrastructure.Outbox;
using SupplyForge.Reporting.Contracts;
using SupplyForge.Reporting.Infrastructure.Data;

namespace SupplyForge.Reporting.Infrastructure.Consumers;

/// <summary>
/// Consumes ProductCostStateV1 outbox events published by Inventory on WAC
/// mutations (M1). Independent version stream from StockBalanceVersion:
/// applies only when event.ProductCostVersion > stored ProductCostVersion.
/// Updates AvgCost (reference column only) on all StockLevel rows matching
/// (ProductId, WarehouseId) — does NOT touch StockValue, which is computed
/// from StockBalanceStateV1's embedded AvgCost. If no StockLevel row exists
/// yet for this product+warehouse, the event is a no-op: StockBalanceStateV1
/// will create the row with the correct AvgCost when it arrives.
/// </summary>
public sealed class ProductCostStateConsumer : IOutboxConsumer
{
    private readonly ReportingDbContext _db;

    public string EventType => "ProductCostState";

    public ProductCostStateConsumer(ReportingDbContext db)
    {
        _db = db;
    }

    public async Task HandleAsync(
        OutboxEventEnvelope envelope,
        CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.Deserialize<ProductCostStateV1>(envelope.Payload)
            ?? throw new InvalidOperationException("Unable to deserialize ProductCostState payload.");

        var rows = await _db.StockLevels
            .Where(x => x.ProductId == payload.ProductId && x.WarehouseId == payload.WarehouseId)
            .ToListAsync(cancellationToken);

        bool anyApplied = false;
        foreach (var row in rows)
        {
            if (payload.ProductCostVersion > row.ProductCostVersion)
            {
                row.AvgCost = payload.AvgCost;
                row.ProductCostVersion = payload.ProductCostVersion;
                anyApplied = true;
            }
        }

        if (!anyApplied)
        {
            return;
        }

        var meta = await _db.ReportMetadata
            .FirstOrDefaultAsync(x => x.ReportName == "StockLevel", cancellationToken);
        if (meta is null)
        {
            _db.ReportMetadata.Add(new Domain.ReportMetadata
            {
                ReportName = "StockLevel",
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
