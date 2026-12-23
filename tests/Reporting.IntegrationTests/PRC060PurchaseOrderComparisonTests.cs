using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Integrations.Infrastructure.Outbox;
using SupplyForge.Reporting.Domain;
using SupplyForge.Reporting.Infrastructure.Consumers;
using SupplyForge.Reporting.Infrastructure.Data;
using Xunit;

namespace SupplyForge.Reporting.IntegrationTests;

/// <summary>
/// PRC-060: per-PO-line comparison of promised vs actual dates, quantities,
/// and quoted vs invoiced price for reporting. Tests the
/// PurchaseOrderComparisonConsumer against a throwaway Reporting database.
/// </summary>
public sealed class PRC060PurchaseOrderComparisonTests : IAsyncLifetime
{
    private string _dbName = string.Empty;
    private ReportingDbContext _db = null!;
    private PurchaseOrderComparisonConsumer _consumer = null!;

    public async Task InitializeAsync()
    {
        _dbName = ThrowawayDatabase.NewName("PRC060");
        await ThrowawayDatabase.CreateAsync(_dbName);

        await using var ctx = new ReportingDbContext(ThrowawayDatabase.Reporting(_dbName));
        await ctx.Database.MigrateAsync();

        _db = new ReportingDbContext(ThrowawayDatabase.Reporting(_dbName));
        _consumer = new PurchaseOrderComparisonConsumer(_db);
    }

    public async Task DisposeAsync()
    {
        _db.Dispose();
        await ThrowawayDatabase.DropAsync(_dbName);
    }

    private static OutboxEventEnvelope Envelope(object payload) =>
        new(Guid.NewGuid(), "PurchaseOrderSent", 1, DateTimeOffset.UtcNow, null, null, null, JsonSerializer.Serialize(payload));

    [Fact]
    public async Task PRC_060_SentEvent_CreatesComparisonRow_PromisedVsActual_Qty_QuotedVsInvoiced()
    {
        var poId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var promisedDate = DateTimeOffset.UtcNow.AddDays(7);

        var payload = new
        {
            poId,
            branchId = branchId.ToString(),
            expectedDate = promisedDate,
            lines = new[]
            {
                new
                {
                    productId,
                    destinationWarehouseId = Guid.NewGuid(),
                    orderedQty = 100m,
                    receivedQty = 30m,
                    unitPrice = 42.50m,
                },
            },
        };

        await _consumer.HandleAsync(Envelope(payload));

        var row = await _db.PurchaseOrderComparisons.SingleAsync(x => x.PurchaseOrderId == poId);

        Assert.Equal(productId, row.ProductId);
        Assert.Equal(branchId, row.BranchId);
        Assert.Equal(100m, row.OrderedQty);
        Assert.Equal(30m, row.ReceivedQty);
        Assert.Null(row.InvoicedQty);
        Assert.Equal(promisedDate, row.PromisedDate);
        Assert.Null(row.ActualDate);
        Assert.Equal(42.50m, row.QuotedPrice);
        Assert.Null(row.InvoicedPrice);
    }

    [Fact]
    public async Task PRC_060_Replay_IsIdempotent_NoDuplicateRows()
    {
        var poId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var branchId = Guid.NewGuid();

        var payload = new
        {
            poId,
            branchId = branchId.ToString(),
            expectedDate = DateTimeOffset.UtcNow.AddDays(5),
            lines = new[]
            {
                new
                {
                    productId,
                    destinationWarehouseId = Guid.NewGuid(),
                    orderedQty = 50m,
                    receivedQty = 10m,
                    unitPrice = 10m,
                },
            },
        };

        var envelope = Envelope(payload);
        await _consumer.HandleAsync(envelope);
        await _consumer.HandleAsync(envelope); // at-least-once replay

        var count = await _db.PurchaseOrderComparisons.CountAsync(x => x.PurchaseOrderId == poId);
        Assert.Equal(1, count);

        var row = await _db.PurchaseOrderComparisons.SingleAsync(x => x.PurchaseOrderId == poId);
        Assert.Equal(50m, row.OrderedQty);
        Assert.Equal(10m, row.ReceivedQty);
        Assert.Equal(10m, row.QuotedPrice);
    }

    [Fact]
    public async Task PRC_060_MultipleLines_CreatesOneRowPerLine()
    {
        var poId = Guid.NewGuid();
        var p1 = Guid.NewGuid();
        var p2 = Guid.NewGuid();
        var branchId = Guid.NewGuid();

        var payload = new
        {
            poId,
            branchId = branchId.ToString(),
            expectedDate = DateTimeOffset.UtcNow.AddDays(3),
            lines = new[]
            {
                new { productId = p1, destinationWarehouseId = Guid.NewGuid(), orderedQty = 10m, receivedQty = 5m, unitPrice = 100m },
                new { productId = p2, destinationWarehouseId = Guid.NewGuid(), orderedQty = 20m, receivedQty = 0m, unitPrice = 200m },
            },
        };

        await _consumer.HandleAsync(Envelope(payload));

        var rows = await _db.PurchaseOrderComparisons
            .Where(x => x.PurchaseOrderId == poId)
            .OrderBy(x => x.ProductId)
            .ToListAsync();

        Assert.Equal(2, rows.Count);
        Assert.Equal(p1, rows[0].ProductId);
        Assert.Equal(10m, rows[0].OrderedQty);
        Assert.Equal(5m, rows[0].ReceivedQty);
        Assert.Equal(100m, rows[0].QuotedPrice);
        Assert.Equal(p2, rows[1].ProductId);
        Assert.Equal(20m, rows[1].OrderedQty);
        Assert.Equal(0m, rows[1].ReceivedQty);
        Assert.Equal(200m, rows[1].QuotedPrice);
    }
}
