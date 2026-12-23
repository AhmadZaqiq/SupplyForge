using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Integrations.Infrastructure.Outbox;
using SupplyForge.Inventory.Contracts.Incoming;
using SupplyForge.Inventory.Infrastructure.Consumers;
using SupplyForge.Inventory.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Security;
using Xunit;

namespace SupplyForge.Inventory.IntegrationTests;

/// <summary>
/// INV-063: the incoming projection must be maintained idempotently from
/// Procurement PO outbox events — opened per line on Send, cleared on Cancel,
/// and the expected date adjusted on revision — with no duplicate rows on
/// replay. Tests drive the consumers directly (the same handlers the outbox
/// dispatcher invokes) against a real throwaway SQL Server database with the
/// real Inventory migrations.
/// </summary>
public sealed class PurchaseOrderIncomingConsumerTests : IAsyncLifetime
{
    private string _dbName = string.Empty;
    private InventoryDbContext _db = null!;

    public async Task InitializeAsync()
    {
        try
        {
            _dbName = ThrowawayDatabase.NewName("InvIncoming");
            await ThrowawayDatabase.CreateAsync(_dbName);
            await using (var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create()))
            {
                await inv.Database.MigrateAsync();
            }

            _db = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        }
        catch
        {
            // xUnit does not call DisposeAsync when InitializeAsync throws.
            await ThrowawayDatabase.CleanupAfterFailedInitializeAsync(_dbName);
            throw;
        }
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await ThrowawayDatabase.DropAsync(_dbName);
    }

    private static OutboxEventEnvelope Envelope(string type, object payload) =>
        new(Guid.NewGuid(), type, 1, DateTimeOffset.UtcNow, null, null, null, JsonSerializer.Serialize(payload));

    private static OutboxEventEnvelope SendEnvelope(
        Guid poId, DateTimeOffset expectedDate, params (Guid ProductId, Guid WarehouseId, decimal Ordered, decimal Received, decimal UnitPrice)[] lines)
    {
        var dto = new PurchaseOrderSentV1(
            poId,
            "branch-1",
            expectedDate,
            lines.Select(l => new PurchaseOrderLineV1(l.ProductId, l.WarehouseId, l.Ordered, l.Received, l.UnitPrice)).ToList());
        return Envelope("PurchaseOrderSent", dto);
    }

    [Fact]
    public async Task INV_063_Sent_OpensIncomingPerLine_AndReplayIsIdempotent()
    {
        var poId = Guid.NewGuid();
        var (p1, w1) = (Guid.NewGuid(), Guid.NewGuid());
        var (p2, w2) = (Guid.NewGuid(), Guid.NewGuid());
        var expectedDate = DateTimeOffset.UtcNow.AddDays(7);

        var envelope = SendEnvelope(poId, expectedDate, (p1, w1, 10m, 2m, 100m), (p2, w2, 5m, 2m, 200m));
        var consumer = new PurchaseOrderSentConsumer(_db);
        await consumer.HandleAsync(envelope);
        await consumer.HandleAsync(envelope); // replay (at-least-once) must not duplicate

        var rows = await _db.IncomingProjections
            .Where(p => p.ExpectedDeliveryId == poId)
            .ToListAsync();

        Assert.Equal(2, rows.Count);
        Assert.Equal(8m, rows.Single(r => r.ProductId == p1).ExpectedQty);   // 10 - 2
        Assert.Equal(3m, rows.Single(r => r.ProductId == p2).ExpectedQty);   // 5 - 2
        Assert.All(rows, r =>
        {
            Assert.Equal(expectedDate, r.ExpectedDate);
            Assert.Equal(poId, r.ExpectedDeliveryId);
        });
    }

    [Fact]
    public async Task INV_063_Sent_SkipsFullyReceivedLine()
    {
        var poId = Guid.NewGuid();
        var (p1, w1) = (Guid.NewGuid(), Guid.NewGuid());
        var (p2, w2) = (Guid.NewGuid(), Guid.NewGuid());

        var envelope = SendEnvelope(poId, DateTimeOffset.UtcNow.AddDays(3), (p1, w1, 4m, 4m, 100m), (p2, w2, 6m, 1m, 200m));
        await new PurchaseOrderSentConsumer(_db).HandleAsync(envelope);

        var rows = await _db.IncomingProjections
            .Where(p => p.ExpectedDeliveryId == poId)
            .ToListAsync();

        Assert.Single(rows);
        Assert.Equal(p2, rows[0].ProductId); // the fully-received line is not projected
        Assert.Equal(5m, rows[0].ExpectedQty);
    }

    [Fact]
    public async Task INV_063_Cancelled_ClearsIncoming()
    {
        var poId = Guid.NewGuid();
        var envelope = SendEnvelope(poId, DateTimeOffset.UtcNow.AddDays(5), (Guid.NewGuid(), Guid.NewGuid(), 10m, 0m, 100m));
        await new PurchaseOrderSentConsumer(_db).HandleAsync(envelope);
        Assert.Equal(1, await _db.IncomingProjections.CountAsync(p => p.ExpectedDeliveryId == poId));

        await new PurchaseOrderCancelledConsumer(_db)
            .HandleAsync(Envelope("PurchaseOrderCancelled", new PurchaseOrderCancelledV1(poId, "branch-1")));

        Assert.Equal(0, await _db.IncomingProjections.CountAsync(p => p.ExpectedDeliveryId == poId));
    }

    [Fact]
    public async Task INV_063_Revised_AdjustsExpectedDate()
    {
        var poId = Guid.NewGuid();
        var original = DateTimeOffset.UtcNow.AddDays(5);
        var revised = original.AddDays(10);

        var send = SendEnvelope(poId, original, (Guid.NewGuid(), Guid.NewGuid(), 10m, 0m, 100m));
        await new PurchaseOrderSentConsumer(_db).HandleAsync(send);
        Assert.Equal(original, (await _db.IncomingProjections.SingleAsync(p => p.ExpectedDeliveryId == poId)).ExpectedDate);

        await new PurchaseOrderExpectedDateRevisedConsumer(_db)
            .HandleAsync(Envelope("PurchaseOrderExpectedDateRevised", new PurchaseOrderExpectedDateRevisedV1(poId, "branch-1", revised)));

        var row = await _db.IncomingProjections.SingleAsync(p => p.ExpectedDeliveryId == poId);
        Assert.Equal(revised, row.ExpectedDate);
    }
}