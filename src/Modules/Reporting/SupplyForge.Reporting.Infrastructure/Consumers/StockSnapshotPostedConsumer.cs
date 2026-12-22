using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Integrations.Infrastructure.Outbox;
using SupplyForge.Reporting.Contracts;
using SupplyForge.Reporting.Infrastructure.Data;

namespace SupplyForge.Reporting.Infrastructure.Consumers;

/// <summary>
/// Consumes StockSnapshotPostedV1 outbox events published during Inventory
/// bootstrap (D1(a)). Applied only if event.StockBalanceVersion > stored
/// StockBalanceVersion (missing row = stored -1). Idempotent: re-delivered
/// snapshots with equal/lower version are rejected.
/// </summary>
public sealed class StockSnapshotPostedConsumer : IOutboxConsumer
{
    private readonly ReportingDbContext _db;

    public string EventType => "StockSnapshotPosted";

    public StockSnapshotPostedConsumer(ReportingDbContext db)
    {
        _db = db;
    }

    public async Task HandleAsync(
        OutboxEventEnvelope envelope,
        CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.Deserialize<StockSnapshotPostedV1>(envelope.Payload)
            ?? throw new InvalidOperationException("Unable to deserialize StockSnapshotPosted payload.");

        var existing = await _db.StockLevels
            .FirstOrDefaultAsync(x =>
                x.ProductId == payload.ProductId
                && x.WarehouseId == payload.WarehouseId
                && x.LocationId == payload.LocationId, cancellationToken);

        int storedVersion = existing is null ? -1 : existing.StockBalanceVersion;
        if (payload.StockBalanceVersion <= storedVersion)
        {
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
