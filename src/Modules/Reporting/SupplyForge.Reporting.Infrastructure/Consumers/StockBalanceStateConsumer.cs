using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Integrations.Infrastructure.Outbox;
using SupplyForge.Reporting.Contracts;
using SupplyForge.Reporting.Infrastructure.Data;

namespace SupplyForge.Reporting.Infrastructure.Consumers;

/// <summary>
/// Consumes StockBalanceStateV1 outbox events published by Inventory on every
/// committed StockBalance mutation (M1…M7). Applies the event only when
/// event.StockBalanceVersion > stored StockBalanceVersion (version guard);
/// missing row = stored version -1. StockValue = OnHand × AvgCost from the
/// same event — never from the StockLevel.AvgCost reference column.
/// </summary>
public sealed class StockBalanceStateConsumer : IOutboxConsumer
{
    private readonly ReportingDbContext _db;

    public string EventType => "StockBalanceState";

    public StockBalanceStateConsumer(ReportingDbContext db)
    {
        _db = db;
    }

    public async Task HandleAsync(
        OutboxEventEnvelope envelope,
        CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.Deserialize<StockBalanceStateV1>(envelope.Payload)
            ?? throw new InvalidOperationException("Unable to deserialize StockBalanceState payload.");

        var existing = await _db.StockLevels
            .FirstOrDefaultAsync(x =>
                x.ProductId == payload.ProductId
                && x.WarehouseId == payload.WarehouseId
                && x.LocationId == payload.LocationId, cancellationToken);

        int storedVersion = existing is null ? -1 : existing.StockBalanceVersion;
        if (payload.StockBalanceVersion <= storedVersion)
        {
            // Duplicate or stale delivery — idempotent no-op.
            return;
        }

        if (existing is null)
        {
            _db.StockLevels.Add(new Domain.StockLevel
            {
                ProductId = payload.ProductId,
                WarehouseId = payload.WarehouseId,
                LocationId = payload.LocationId,
                BranchId = payload.BranchId,
                OnHand = payload.OnHand,
                Reserved = payload.Reserved,
                AvgCost = payload.AvgCost,
                StockValue = payload.OnHand * payload.AvgCost,
                StockBalanceVersion = payload.StockBalanceVersion,
                ProductCostVersion = payload.ProductCostVersion,
            });
        }
        else
        {
            existing.OnHand = payload.OnHand;
            existing.Reserved = payload.Reserved;
            existing.BranchId = payload.BranchId;
            existing.AvgCost = payload.AvgCost;
            existing.StockValue = payload.OnHand * payload.AvgCost;
            existing.StockBalanceVersion = payload.StockBalanceVersion;
            existing.ProductCostVersion = payload.ProductCostVersion;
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
