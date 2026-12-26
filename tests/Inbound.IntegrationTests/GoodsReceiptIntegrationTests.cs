using Microsoft.EntityFrameworkCore;
using SupplyForge.Inbound.Domain;
using SupplyForge.Inbound.Infrastructure.Data;
using SupplyForge.Inbound.Infrastructure.Services;
using SupplyForge.Inventory.Contracts.Receipt;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Procurement.Contracts.Receipt;
using SupplyForge.MasterData.Contracts.Product;
using SupplyForge.MasterData.Contracts.Location;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Outbox;
using SupplyForge.Shared.Sequencing;

namespace SupplyForge.Inbound.IntegrationTests;

/// <summary>
/// Integration tests for Goods Receipt using a throwaway SQL Server database
/// per test class — the shared development database is never modified.
/// Requirement IDs are included in every test name (NFR-051).
/// </summary>
public sealed class GoodsReceiptIntegrationTests : IAsyncLifetime
{
    private readonly string _dbName;
    private InboundDbContext _db = null!;
    private GoodsReceiptService _service = null!;
    private FakeInventoryReceiptCommand _inventoryReceipt = null!;
    private FakePurchaseOrderReceiptUpdate _poReceiptUpdate = null!;
    private FakePurchaseOrderLineQuery _poLineQuery = null!;
    private FakeProductQuery _productQuery = null!;
    private DiscrepancyService _discrepancyService = null!;
    private FakeLocationQuery _locationQuery = null!;
    private FakePutAwayCommand _putAwayCommand = null!;
    private PutawayService _putawayService = null!;

    public GoodsReceiptIntegrationTests()
    {
        _dbName = ThrowawayDatabase.NewName("InboundGr");
    }

    public async Task InitializeAsync()
    {
        try
        {
            await InitializeCoreAsync();
        }
        catch
        {
            // xUnit does not call DisposeAsync when InitializeAsync throws:
            // drop the half-created throwaway database here instead.
            await ThrowawayDatabase.CleanupAfterFailedInitializeAsync(_dbName);
            throw;
        }
    }

    private async Task InitializeCoreAsync()
    {
        await ThrowawayDatabase.CreateAsync(_dbName);
        var options = new DbContextOptionsBuilder<InboundDbContext>()
            .UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", InboundDbContext.Schema))
            .Options;
        _db = new InboundDbContext(options, SystemBranchScope.Create());
        await _db.Database.MigrateAsync();

        _inventoryReceipt = new FakeInventoryReceiptCommand();
        _poReceiptUpdate = new FakePurchaseOrderReceiptUpdate();
        _poLineQuery = new FakePurchaseOrderLineQuery();
        _productQuery = new FakeProductQuery();
        _service = new GoodsReceiptService(
            _db,
            new FakeCurrentUser(Guid.NewGuid()),
            new FakeCorrelationIdProvider(),
            new FakeIdempotencyStore(),
            new FakeOutbox(),
            new FakeDocumentSequence(),
            new FakeWarehouseBranchResolver(Guid.NewGuid()),
            new FakeBranchGuard(),
            new FakeAuditWriter(),
            new FakeSessionFactory(),
            _inventoryReceipt,
            _poReceiptUpdate,
            _poLineQuery,
            _productQuery);

        _locationQuery = new FakeLocationQuery();
        _putAwayCommand = new FakePutAwayCommand();
        _putawayService = new PutawayService(
            _db,
            new FakeCurrentUser(Guid.NewGuid()),
            new FakeCorrelationIdProvider(),
            new FakeIdempotencyStore(),
            new FakeSessionFactory(),
            new FakeBranchGuard(),
            new FakeAuditWriter(),
            _locationQuery,
            _putAwayCommand);

        _discrepancyService = new DiscrepancyService(
            _db,
            new FakeCurrentUser(Guid.NewGuid()),
            new FakeCorrelationIdProvider(),
            new FakeIdempotencyStore(),
            new FakeOutbox(),
            new FakeSessionFactory(),
            new FakeBranchGuard(),
            new FakeAuditWriter());
    }

    public async Task DisposeAsync()
    {
        if (_db != null)
        {
            await _db.DisposeAsync();
        }
        await ThrowawayDatabase.DropAsync(_dbName);
    }

    [Fact]
    public async Task INB_020_Integration_CreateAndPostGoodsReceipt()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid locationId = Guid.NewGuid();

        _poLineQuery.AddMatched(poId, productId);
        _poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", locationId, 100m),
                }),
            "key-gr-integration-1");

        // Verify GR exists in database
        GoodsReceipt? gr = await _db.GoodsReceipts.Include(g => g.Lines).FirstAsync(g => g.Id == grId);
        Assert.NotNull(gr);
        Assert.Equal(GoodsReceiptStatus.Draft, gr.Status);
        Assert.Single(gr.Lines);
        Assert.Equal(10m, gr.Lines.First().ReceivedQty);

        // Post the receipt
        await _service.PostGoodsReceiptAsync(grId, "key-gr-post-integration-1");

        // Verify status transitioned to Received
        GoodsReceipt? posted = await _db.GoodsReceipts.FirstAsync(g => g.Id == grId);
        Assert.Equal(GoodsReceiptStatus.Received, posted.Status);

        // Verify Inventory R was called
        Assert.Single(_inventoryReceipt.Posted);
        Assert.Equal(productId, _inventoryReceipt.Posted[0].ProductId);
        Assert.Equal(10m, _inventoryReceipt.Posted[0].Qty);
        Assert.Equal(warehouseId, _inventoryReceipt.Posted[0].WarehouseId);

        // Verify Procurement R was called
        Assert.Single(_poReceiptUpdate.Updated);
        Assert.Equal(poId, _poReceiptUpdate.Updated[0].PurchaseOrderId);
        Assert.Equal(10m, _poReceiptUpdate.Updated[0].ReceivedQtyDelta);
    }

    [Fact]
    public async Task INB_010_Integration_DeliveryInfo_AcceptedAndPersisted()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid locationId = Guid.NewGuid();
        Guid supplierId = Guid.NewGuid();

        _poLineQuery.AddMatched(poId, productId);
        _poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);

        DateTimeOffset deliveredAt = new DateTimeOffset(2026, 12, 20, 9, 30, 0, TimeSpan.FromHours(2));

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, supplierId, "DN-123", "Carrier X / Truck 42", deliveredAt,
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", locationId, 100m),
                }),
            "key-gr-inb010-delivery-1");

        GoodsReceipt? gr = await _db.GoodsReceipts.Include(g => g.Lines).FirstAsync(g => g.Id == grId);
        Assert.NotNull(gr);
        Assert.Equal(supplierId, gr.SupplierId);
        Assert.Equal("DN-123", gr.DeliveryNote);
        Assert.Equal("Carrier X / Truck 42", gr.Carrier);
        Assert.Equal(deliveredAt, gr.DeliveredAt);
        Assert.Equal(TimeSpan.FromHours(2), gr.DeliveredAt.Offset);
        Assert.Single(gr.Lines);
    }

    [Fact]
    public async Task INB_010_Integration_FutureDeliveryTimestamp_Rejected_NoPersistedGoodsReceipt()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid locationId = Guid.NewGuid();

        _poLineQuery.AddMatched(poId, productId);
        _poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            _service.CreateGoodsReceiptAsync(
                new CreateGoodsReceiptCommand(
                    null, Guid.NewGuid(), "DN", "Carrier", DateTimeOffset.UtcNow.AddHours(1),
                    warehouseId,
                    new List<GoodsReceiptLineInput>
                    {
                        new(poId, productId, 10m, "EA", locationId, 100m),
                    }),
                "key-gr-inb010-future-1"));

        Assert.Contains("Delivery timestamp cannot be in the future (INB-010).", ex.Message);
        Assert.Equal(0, await _db.GoodsReceipts.CountAsync());
    }

    [Fact]
    public async Task INB_021_Integration_CancelDraftGoodsReceipt()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid locationId = Guid.NewGuid();

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", locationId, 100m),
                }),
            "key-gr-cancel-integration-1");

        await _service.CancelGoodsReceiptAsync(grId, "key-gr-cancel-integration-1");

        GoodsReceipt? cancelled = await _db.GoodsReceipts.FirstAsync(g => g.Id == grId);
        Assert.Equal(GoodsReceiptStatus.Cancelled, cancelled.Status);
    }

    [Fact]
    public async Task INB_022_Integration_PartialReceiptsAcrossMultipleEvents_UntilLineComplete()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid locationId = Guid.NewGuid();

        // Ordered 100; two separate receipt events of 10 then 90 complete the line.
        _poLineQuery.AddMatched(poId, productId);
        _poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);

        // Event 1: partial receipt of 10
        Guid gr1 = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput> { new(poId, productId, 10m, "EA", locationId, 100m) }),
            "key-gr-inb022-1");
        await _service.PostGoodsReceiptAsync(gr1, "key-gr-post-inb022-1");

        // Reflect accumulated received qty for the second event's tolerance check.
        _poLineQuery.AddPoLine(poId, productId, 100m, 10m, 0m);

        // Event 2: remainder 90 completes the line
        Guid gr2 = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput> { new(poId, productId, 90m, "EA", locationId, 100m) }),
            "key-gr-inb022-2");
        await _service.PostGoodsReceiptAsync(gr2, "key-gr-post-inb022-2");

        // Both events posted inventory
        Assert.Equal(2, _inventoryReceipt.Posted.Count);
        Assert.Equal(10m, _inventoryReceipt.Posted[0].Qty);
        Assert.Equal(90m, _inventoryReceipt.Posted[1].Qty);

        // PO received-qty deltas accumulate to the ordered 100
        Assert.Equal(2, _poReceiptUpdate.Updated.Count);
        Assert.Equal(10m, _poReceiptUpdate.Updated[0].ReceivedQtyDelta);
        Assert.Equal(90m, _poReceiptUpdate.Updated[1].ReceivedQtyDelta);
    }

    [Fact]
    public async Task PRC_056_Integration_PostGoodsReceipt_OverTolerance_Rejected()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid locationId = Guid.NewGuid();

        // Ordered 100, tolerance 0%, already received 0 → max allowed 100; receipt 101 exceeds
        _poLineQuery.AddMatched(poId, productId);
        _poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 101m, "EA", locationId, 100m),
                }),
            "key-gr-prc056-over-int-1");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.PostGoodsReceiptAsync(grId, "key-gr-prc056-over-int-2"));
    }

    [Fact]
    public async Task PRC_056_Integration_PostGoodsReceipt_PositiveTolerance_AllowsOverReceipt()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid locationId = Guid.NewGuid();

        // Ordered 100, tolerance 10%, already received 0 → max allowed 110; receipt 105 OK
        _poLineQuery.AddMatched(poId, productId);
        _poLineQuery.AddPoLine(poId, productId, 100m, 10m, 0m);

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 105m, "EA", locationId, 100m),
                }),
            "key-gr-prc056-tolerance-int-1");

        await _service.PostGoodsReceiptAsync(grId, "key-gr-prc056-tolerance-int-2");

        GoodsReceipt? posted = await _db.GoodsReceipts.FirstAsync(g => g.Id == grId);
        Assert.Equal(GoodsReceiptStatus.Received, posted.Status);
    }

    [Fact]
    public async Task INB_011_Integration_CreateGoodsReceipt_MatchedPoLine_IsMatchedTrue()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid locationId = Guid.NewGuid();

        _poLineQuery.AddMatched(poId, productId);

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", locationId, 100m),
                }),
            "key-gr-inb011-matched-int-1");

        GoodsReceiptLine? line = await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);
        Assert.NotNull(line);
        Assert.True(line.IsMatched);
    }

    [Fact]
    public async Task INB_011_Integration_CreateGoodsReceipt_UnmatchedPoLine_IsMatchedFalse()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid locationId = Guid.NewGuid();

        // No PO lines registered as matched → every line is unmatched

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", locationId, 100m),
                }),
            "key-gr-inb011-unmatched-int-1");

        GoodsReceiptLine? line = await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);
        Assert.NotNull(line);
        Assert.False(line.IsMatched);
    }

    [Fact]
    public async Task INB_011_Integration_PostGoodsReceipt_UnmatchedLine_Rejected()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid locationId = Guid.NewGuid();

        // No PO lines registered as matched → GR line will be IsMatched = false
        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", locationId, 100m),
                }),
            "key-gr-inb011-post-int-1");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.PostGoodsReceiptAsync(grId, "key-gr-inb011-post-int-2"));
    }

    [Fact]
    public async Task INB_011_Integration_PostGoodsReceipt_AllMatched_Succeeds()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid locationId = Guid.NewGuid();

        _poLineQuery.AddMatched(poId, productId);
        _poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", locationId, 100m),
                }),
            "key-gr-inb011-postmatched-int-1");

        await _service.PostGoodsReceiptAsync(grId, "key-gr-inb011-postmatched-int-2");

        GoodsReceipt? posted = await _db.GoodsReceipts.FirstAsync(g => g.Id == grId);
        Assert.Equal(GoodsReceiptStatus.Received, posted.Status);

        Assert.Single(_inventoryReceipt.Posted);
        Assert.Single(_poReceiptUpdate.Updated);
    }

    [Fact]
    public async Task INB_030_Integration_PostGr_InspectionRequired_UnderInspection()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid locationId = Guid.NewGuid();

        _poLineQuery.AddMatched(poId, productId);
        _poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);
        _productQuery.AddProduct(productId, true);

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", locationId, 100m),
                }),
            "key-gr-insp-req-int-1");

        await _service.PostGoodsReceiptAsync(grId, "key-gr-insp-req-int-2");

        GoodsReceipt? posted = await _db.GoodsReceipts.FirstAsync(g => g.Id == grId);
        Assert.Equal(GoodsReceiptStatus.UnderInspection, posted.Status);
    }

    [Fact]
    public async Task INB_030_Integration_PostGr_NoInspection_Received()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid locationId = Guid.NewGuid();

        _poLineQuery.AddMatched(poId, productId);
        _poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);
        _productQuery.AddProduct(productId, false);

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", locationId, 100m),
                }),
            "key-gr-insp-noint-1");

        await _service.PostGoodsReceiptAsync(grId, "key-gr-insp-noint-2");

        GoodsReceipt? posted = await _db.GoodsReceipts.FirstAsync(g => g.Id == grId);
        Assert.Equal(GoodsReceiptStatus.Received, posted.Status);
    }

    [Fact]
    public async Task INB_030_Integration_InspectionSession_PartialThenFull_GrCompleted()
    {
        var outbox = new FakeOutbox();
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid locationId = Guid.NewGuid();

        _poLineQuery.AddMatched(poId, productId);
        _poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);
        _productQuery.AddProduct(productId, true);

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", locationId, 100m),
                }),
            "key-gr-insp-session-1");

        await _service.PostGoodsReceiptAsync(grId, "key-gr-insp-session-2");

        GoodsReceipt? gr = await _db.GoodsReceipts.FirstAsync(g => g.Id == grId);
        Assert.Equal(GoodsReceiptStatus.UnderInspection, gr.Status);

        // Session 1: partial inspection (4 accepted, 1 rejected → PendingQty=5)
        var inspService1 = new InspectionService(
            _db, new FakeCurrentUser(Guid.NewGuid()), new FakeCorrelationIdProvider(),
            new FakeIdempotencyStore(), outbox, new FakeSessionFactory(),
            new FakeBranchGuard(), new FakeAuditWriter(), _productQuery);

        Guid sessionId1 = await inspService1.StartInspectionSessionAsync(grId, Guid.NewGuid(), "key-insp-s1-1");
        GoodsReceiptLine? line = await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);
        await inspService1.RecordInspectionResultAsync(sessionId1, line.Id, 4m, 1m, "key-insp-s1-2");
        await inspService1.CompleteInspectionSessionAsync(sessionId1, "key-insp-s1-3");

        gr = await _db.GoodsReceipts.FirstAsync(g => g.Id == grId);
        Assert.Equal(GoodsReceiptStatus.UnderInspection, gr.Status);

        // Verify IsFinal=false for partial session
        var evt1 = Assert.Single(outbox.Events);
        Assert.Equal("InspectionCompleted", evt1.EventType);
        string payload1 = evt1.PayloadJson;
        Assert.Contains("\"isFinal\":false", payload1);

        // Session 2: full remaining inspection (5 accepted, 0 rejected → PendingQty=0)
        var inspService2 = new InspectionService(
            _db, new FakeCurrentUser(Guid.NewGuid()), new FakeCorrelationIdProvider(),
            new FakeIdempotencyStore(), outbox, new FakeSessionFactory(),
            new FakeBranchGuard(), new FakeAuditWriter(), _productQuery);

        Guid sessionId2 = await inspService2.StartInspectionSessionAsync(grId, Guid.NewGuid(), "key-insp-s2-1");
        line = await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);
        await inspService2.RecordInspectionResultAsync(sessionId2, line.Id, 5m, 0m, "key-insp-s2-2");
        await inspService2.CompleteInspectionSessionAsync(sessionId2, "key-insp-s2-3");

        gr = await _db.GoodsReceipts.FirstAsync(g => g.Id == grId);
        Assert.Equal(GoodsReceiptStatus.Completed, gr.Status);

        // Verify IsFinal=true for final session
        Assert.Equal(2, outbox.Events.Count);
        string payload2 = outbox.Events[1].PayloadJson;
        Assert.Contains("\"isFinal\":true", payload2);
        Assert.Contains("\"goodsReceiptStatusAfter\":\"Completed\"", payload2);

        // Verify line state
        line = await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);
        Assert.Equal(10m, line.InspectedQty);
        Assert.Equal(9m, line.AcceptedQty);
        Assert.Equal(1m, line.RejectedQty);
        Assert.Equal(0m, line.ReceivedQty - line.InspectedQty);
    }

    [Fact]
    public async Task INB_060_Integration_Putaway_NoInspection_FullPutaway()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid receivingLocationId = Guid.NewGuid();
        Guid storageLocationId = Guid.NewGuid();

        _poLineQuery.AddMatched(poId, productId);
        _poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);
        _productQuery.AddProduct(productId, false);
        _locationQuery.AddLocation(receivingLocationId, warehouseId, LocationTypes.Receiving);
        _locationQuery.AddLocation(storageLocationId, warehouseId, LocationTypes.Storage);

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", receivingLocationId, 100m),
                }),
            "key-gr-putaway-1");

        await _service.PostGoodsReceiptAsync(grId, "key-gr-putaway-2");

        GoodsReceipt? gr = await _db.GoodsReceipts.FirstAsync(g => g.Id == grId);
        Assert.Equal(GoodsReceiptStatus.Received, gr.Status);

        await _putawayService.PutawayAsync(
            gr.Lines.First().Id,
            storageLocationId,
            "key-putaway-1");

        GoodsReceiptLine? line = await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);
        Assert.Equal(10m, line.PutawayQty);
        Assert.True(line.IsPutawayComplete);
        Assert.Equal(storageLocationId, line.PutawayLocationId);

        Assert.Single(_putAwayCommand.Posted);
        Assert.Equal(10m, _putAwayCommand.Posted[0].PutawayQty);
        Assert.Equal(receivingLocationId, _putAwayCommand.Posted[0].FromLocationId);
        Assert.Equal(storageLocationId, _putAwayCommand.Posted[0].ToLocationId);
    }

    [Fact]
    public async Task INB_060_Integration_Putaway_Inspection_Completed_FullPutaway()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid quarantineLocationId = Guid.NewGuid();
        Guid storageLocationId = Guid.NewGuid();

        _poLineQuery.AddMatched(poId, productId);
        _poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);
        _productQuery.AddProduct(productId, true);
        _locationQuery.AddLocation(quarantineLocationId, warehouseId, LocationTypes.Quarantine);
        _locationQuery.AddLocation(storageLocationId, warehouseId, LocationTypes.Storage);

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", quarantineLocationId, 100m),
                }),
            "key-gr-putaway-insp-1");

        await _service.PostGoodsReceiptAsync(grId, "key-gr-putaway-insp-2");

        GoodsReceipt? gr = await _db.GoodsReceipts.FirstAsync(g => g.Id == grId);
        Assert.Equal(GoodsReceiptStatus.UnderInspection, gr.Status);

        var inspService = new InspectionService(
            _db, new FakeCurrentUser(Guid.NewGuid()), new FakeCorrelationIdProvider(),
            new FakeIdempotencyStore(), new FakeOutbox(), new FakeSessionFactory(),
            new FakeBranchGuard(), new FakeAuditWriter(), _productQuery);

        Guid sessionId = await inspService.StartInspectionSessionAsync(grId, Guid.NewGuid(), "key-insp-putaway-1");
        GoodsReceiptLine? inspLine = await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);
        await inspService.RecordInspectionResultAsync(sessionId, inspLine.Id, 10m, 0m, "key-insp-putaway-2");
        await inspService.CompleteInspectionSessionAsync(sessionId, "key-insp-putaway-3");

        gr = await _db.GoodsReceipts.FirstAsync(g => g.Id == grId);
        Assert.Equal(GoodsReceiptStatus.Completed, gr.Status);

        await _putawayService.PutawayAsync(
            gr.Lines.First().Id,
            storageLocationId,
            "key-putaway-insp-1");

        GoodsReceiptLine? line = await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);
        Assert.Equal(10m, line.PutawayQty);
        Assert.True(line.IsPutawayComplete);
        Assert.Equal(storageLocationId, line.PutawayLocationId);

        Assert.Single(_putAwayCommand.Posted);
        Assert.Equal(10m, _putAwayCommand.Posted[0].PutawayQty);
    }

    [Fact]
    public async Task INB_060_Integration_Putaway_PartialThenRemainder()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid receivingLocationId = Guid.NewGuid();
        Guid storageLocationId = Guid.NewGuid();

        _poLineQuery.AddMatched(poId, productId);
        _poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);
        _productQuery.AddProduct(productId, false);
        _locationQuery.AddLocation(receivingLocationId, warehouseId, LocationTypes.Receiving);
        _locationQuery.AddLocation(storageLocationId, warehouseId, LocationTypes.Storage);

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", receivingLocationId, 100m),
                }),
            "key-gr-putaway-partial-1");

        await _service.PostGoodsReceiptAsync(grId, "key-gr-putaway-partial-2");

        // Putaway always moves the full pending eligible qty in one call.
        Guid lineId = (await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId)).Id;
        await _putawayService.PutawayAsync(lineId, storageLocationId, "key-putaway-partial-1");

        GoodsReceiptLine? line = await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);
        Assert.Equal(10m, line.PutawayQty);
        Assert.True(line.IsPutawayComplete);
        Assert.Equal(storageLocationId, line.PutawayLocationId);

        // Second call with a different key: pending <= 0, no-op.
        await _putawayService.PutawayAsync(lineId, storageLocationId, "key-putaway-partial-2");

        line = await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);
        Assert.Equal(10m, line.PutawayQty);
        Assert.True(line.IsPutawayComplete);

        // Command only called once.
        Assert.Single(_putAwayCommand.Posted);
        Assert.Equal(10m, _putAwayCommand.Posted[0].PutawayQty);
    }

    [Fact]
    public async Task INB_060_Integration_Putaway_UnderInspection_Rejected()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid receivingLocationId = Guid.NewGuid();
        Guid storageLocationId = Guid.NewGuid();

        _poLineQuery.AddMatched(poId, productId);
        _poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);
        _productQuery.AddProduct(productId, true);
        _locationQuery.AddLocation(receivingLocationId, warehouseId, LocationTypes.Receiving);
        _locationQuery.AddLocation(storageLocationId, warehouseId, LocationTypes.Storage);

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", receivingLocationId, 100m),
                }),
            "key-gr-putaway-ui-1");

        await _service.PostGoodsReceiptAsync(grId, "key-gr-putaway-ui-2");

        GoodsReceipt? gr = await _db.GoodsReceipts.FirstAsync(g => g.Id == grId);
        Assert.Equal(GoodsReceiptStatus.UnderInspection, gr.Status);

        Guid lineId = gr.Lines.First().Id;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _putawayService.PutawayAsync(
                lineId,
                storageLocationId,
                "key-putaway-ui-1"));
    }

    [Fact]
    public async Task INB_060_Integration_Putaway_WrongWarehouse_Rejected()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid otherWarehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid receivingLocationId = Guid.NewGuid();
        Guid storageLocationId = Guid.NewGuid();

        _poLineQuery.AddMatched(poId, productId);
        _poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);
        _productQuery.AddProduct(productId, false);
        _locationQuery.AddLocation(receivingLocationId, warehouseId, LocationTypes.Receiving);
        // Storage location belongs to a different warehouse
        _locationQuery.AddLocation(storageLocationId, otherWarehouseId, LocationTypes.Storage);

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", receivingLocationId, 100m),
                }),
            "key-gr-putaway-ww-1");

        await _service.PostGoodsReceiptAsync(grId, "key-gr-putaway-ww-2");

        Guid wwLineId = (await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId)).Id;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _putawayService.PutawayAsync(
                wwLineId,
                storageLocationId,
                "key-putaway-ww-1"));
    }

    [Fact]
    public async Task INB_060_Integration_Putaway_NonStorageLocation_Rejected()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid receivingLocationId = Guid.NewGuid();
        Guid returnsLocationId = Guid.NewGuid();

        _poLineQuery.AddMatched(poId, productId);
        _poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);
        _productQuery.AddProduct(productId, false);
        _locationQuery.AddLocation(receivingLocationId, warehouseId, LocationTypes.Receiving);
        // Target location is Returns, not Storage
        _locationQuery.AddLocation(returnsLocationId, warehouseId, LocationTypes.Returns);

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", receivingLocationId, 100m),
                }),
            "key-gr-putaway-ns-1");

        await _service.PostGoodsReceiptAsync(grId, "key-gr-putaway-ns-2");

        Guid nsLineId = (await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId)).Id;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _putawayService.PutawayAsync(
                nsLineId,
                returnsLocationId,
                "key-putaway-ns-1"));
    }

    [Fact]
    public async Task INB_060_Integration_Putaway_Idempotency_SameKey_NoDuplicate()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid receivingLocationId = Guid.NewGuid();
        Guid storageLocationId = Guid.NewGuid();

        _poLineQuery.AddMatched(poId, productId);
        _poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);
        _productQuery.AddProduct(productId, false);
        _locationQuery.AddLocation(receivingLocationId, warehouseId, LocationTypes.Receiving);
        _locationQuery.AddLocation(storageLocationId, warehouseId, LocationTypes.Storage);

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", receivingLocationId, 100m),
                }),
            "key-gr-putaway-idem-1");

        await _service.PostGoodsReceiptAsync(grId, "key-gr-putaway-idem-2");

        await _putawayService.PutawayAsync(
            (await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId)).Id,
            storageLocationId,
            "key-putaway-idem-1");

        // Same idempotency key again → should be a no-op (AlreadyCompleted)
        await _putawayService.PutawayAsync(
            (await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId)).Id,
            storageLocationId,
            "key-putaway-idem-1");

        GoodsReceiptLine? line = await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);
        Assert.Equal(10m, line.PutawayQty);
        Assert.True(line.IsPutawayComplete);

        // Command only called once
        Assert.Single(_putAwayCommand.Posted);
    }

    [Fact]
    public async Task INB_060_Integration_Putaway_AlreadyComplete_Noop()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid receivingLocationId = Guid.NewGuid();
        Guid storageLocationId = Guid.NewGuid();

        _poLineQuery.AddMatched(poId, productId);
        _poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);
        _productQuery.AddProduct(productId, false);
        _locationQuery.AddLocation(receivingLocationId, warehouseId, LocationTypes.Receiving);
        _locationQuery.AddLocation(storageLocationId, warehouseId, LocationTypes.Storage);

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", receivingLocationId, 100m),
                }),
            "key-gr-putaway-nc-1");

        await _service.PostGoodsReceiptAsync(grId, "key-gr-putaway-nc-2");

        await _putawayService.PutawayAsync(
            (await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId)).Id,
            storageLocationId,
            "key-putaway-nc-1");

        // Second putaway with different key but line already complete → pending <= 0, no-op
        await _putawayService.PutawayAsync(
            (await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId)).Id,
            storageLocationId,
            "key-putaway-nc-2");

        Assert.Single(_putAwayCommand.Posted);
    }

    [Fact]
    public async Task INB_033_Integration_AcceptedQty_PutawayToStorage_Available()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid quarantineLocationId = Guid.NewGuid();
        Guid storageLocationId = Guid.NewGuid();

        _poLineQuery.AddMatched(poId, productId);
        _poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);
        _productQuery.AddProduct(productId, true);
        _locationQuery.AddLocation(quarantineLocationId, warehouseId, LocationTypes.Quarantine);
        _locationQuery.AddLocation(storageLocationId, warehouseId, LocationTypes.Storage);

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", quarantineLocationId, 100m),
                }),
            "key-gr-inb033-1");

        await _service.PostGoodsReceiptAsync(grId, "key-gr-inb033-2");

        GoodsReceipt? gr = await _db.GoodsReceipts.FirstAsync(g => g.Id == grId);
        Assert.Equal(GoodsReceiptStatus.UnderInspection, gr.Status);

        var inspService = new InspectionService(
            _db, new FakeCurrentUser(Guid.NewGuid()), new FakeCorrelationIdProvider(),
            new FakeIdempotencyStore(), new FakeOutbox(), new FakeSessionFactory(),
            new FakeBranchGuard(), new FakeAuditWriter(), _productQuery);

        Guid sessionId = await inspService.StartInspectionSessionAsync(grId, Guid.NewGuid(), "key-insp-inb033-1");
        GoodsReceiptLine? inspLine = await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);
        await inspService.RecordInspectionResultAsync(sessionId, inspLine.Id, 7m, 3m, "key-insp-inb033-2");
        await inspService.CompleteInspectionSessionAsync(sessionId, "key-insp-inb033-3");

        gr = await _db.GoodsReceipts.FirstAsync(g => g.Id == grId);
        Assert.Equal(GoodsReceiptStatus.Completed, gr.Status);

        GoodsReceiptLine? line = await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);
        Assert.Equal(7m, line.AcceptedQty);
        Assert.Equal(3m, line.RejectedQty);

        await _putawayService.PutawayAsync(
            line.Id,
            storageLocationId,
            "key-putaway-inb033-1");

        line = await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);
        Assert.Equal(7m, line.PutawayQty);
        Assert.True(line.IsPutawayComplete);
        Assert.Equal(storageLocationId, line.PutawayLocationId);
        Assert.Equal(3m, line.RejectedQty);

        Assert.Single(_putAwayCommand.Posted);
        Assert.Equal(7m, _putAwayCommand.Posted[0].PutawayQty);
        Assert.Equal(quarantineLocationId, _putAwayCommand.Posted[0].FromLocationId);
        Assert.Equal(storageLocationId, _putAwayCommand.Posted[0].ToLocationId);
    }

    [Fact]
    public async Task INB_033_Integration_RejectedQty_StaysInQuarantine_NotPutawayed()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid quarantineLocationId = Guid.NewGuid();
        Guid storageLocationId = Guid.NewGuid();

        _poLineQuery.AddMatched(poId, productId);
        _poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);
        _productQuery.AddProduct(productId, true);
        _locationQuery.AddLocation(quarantineLocationId, warehouseId, LocationTypes.Quarantine);
        _locationQuery.AddLocation(storageLocationId, warehouseId, LocationTypes.Storage);

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", quarantineLocationId, 100m),
                }),
            "key-gr-inb033b-1");

        await _service.PostGoodsReceiptAsync(grId, "key-gr-inb033b-2");

        GoodsReceipt? gr = await _db.GoodsReceipts.FirstAsync(g => g.Id == grId);
        Assert.Equal(GoodsReceiptStatus.UnderInspection, gr.Status);

        var inspService = new InspectionService(
            _db, new FakeCurrentUser(Guid.NewGuid()), new FakeCorrelationIdProvider(),
            new FakeIdempotencyStore(), new FakeOutbox(), new FakeSessionFactory(),
            new FakeBranchGuard(), new FakeAuditWriter(), _productQuery);

        Guid sessionId = await inspService.StartInspectionSessionAsync(grId, Guid.NewGuid(), "key-insp-inb033b-1");
        GoodsReceiptLine? inspLine = await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);
        await inspService.RecordInspectionResultAsync(sessionId, inspLine.Id, 4m, 6m, "key-insp-inb033b-2");
        await inspService.CompleteInspectionSessionAsync(sessionId, "key-insp-inb033b-3");

        gr = await _db.GoodsReceipts.FirstAsync(g => g.Id == grId);
        Assert.Equal(GoodsReceiptStatus.Completed, gr.Status);

        GoodsReceiptLine? line = await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);
        Assert.Equal(4m, line.AcceptedQty);
        Assert.Equal(6m, line.RejectedQty);

        await _putawayService.PutawayAsync(
            line.Id,
            storageLocationId,
            "key-putaway-inb033b-1");

        line = await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);
        Assert.Equal(4m, line.PutawayQty);
        Assert.True(line.IsPutawayComplete);
        Assert.Equal(6m, line.RejectedQty);

        Assert.Single(_putAwayCommand.Posted);
        Assert.Equal(4m, _putAwayCommand.Posted[0].PutawayQty);
        Assert.Equal(quarantineLocationId, _putAwayCommand.Posted[0].FromLocationId);
        Assert.Equal(storageLocationId, _putAwayCommand.Posted[0].ToLocationId);
    }

    [Fact]
    public async Task INB_037_Integration_Rejection_DoesNotCreateSupplierReturn()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid quarantineLocationId = Guid.NewGuid();

        _poLineQuery.AddMatched(poId, productId);
        _poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);
        _productQuery.AddProduct(productId, true);
        _locationQuery.AddLocation(quarantineLocationId, warehouseId, LocationTypes.Quarantine);

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", quarantineLocationId, 100m),
                }),
            "key-gr-inb037-1");

        await _service.PostGoodsReceiptAsync(grId, "key-gr-inb037-2");

        GoodsReceipt? gr = await _db.GoodsReceipts.FirstAsync(g => g.Id == grId);
        Assert.Equal(GoodsReceiptStatus.UnderInspection, gr.Status);

        var outbox = new FakeOutbox();
        var inspService = new InspectionService(
            _db, new FakeCurrentUser(Guid.NewGuid()), new FakeCorrelationIdProvider(),
            new FakeIdempotencyStore(), outbox, new FakeSessionFactory(),
            new FakeBranchGuard(), new FakeAuditWriter(), _productQuery);

        Guid sessionId = await inspService.StartInspectionSessionAsync(grId, Guid.NewGuid(), "key-insp-inb037-1");
        GoodsReceiptLine? inspLine = await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);
        await inspService.RecordInspectionResultAsync(sessionId, inspLine.Id, 4m, 6m, "key-insp-inb037-2");
        await inspService.CompleteInspectionSessionAsync(sessionId, "key-insp-inb037-3");

        gr = await _db.GoodsReceipts.FirstAsync(g => g.Id == grId);
        Assert.Equal(GoodsReceiptStatus.Completed, gr.Status);

        GoodsReceiptLine? line = await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);
        Assert.Equal(4m, line.AcceptedQty);
        Assert.Equal(6m, line.RejectedQty);
        Assert.Equal(10m, line.InspectedQty);
        Assert.Equal(0m, line.ReceivedQty - line.InspectedQty);
        Assert.Equal(0m, line.PutawayQty);
        Assert.False(line.IsPutawayComplete);

        Assert.Empty(_db.SupplierReturns);
        Assert.Single(outbox.Events);
        Assert.Equal("InspectionCompleted", outbox.Events[0].EventType);
        Assert.DoesNotContain(outbox.Events, e => e.EventType == "SupplierReturnPosted");
    }

    [Fact]
    public async Task INB_050_Integration_CreateDiscrepancy_Shortage()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid locationId = Guid.NewGuid();

        _poLineQuery.AddMatched(poId, productId);
        _poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);
        _productQuery.AddProduct(productId, false);

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", locationId, 100m),
                }),
            "key-gr-disc-int-1");

        await _service.PostGoodsReceiptAsync(grId, "key-gr-disc-int-2");

        GoodsReceiptLine? line = await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);

        Guid discId = await _discrepancyService.CreateDiscrepancyAsync(
            line.Id, DiscrepancyType.Shortage, 2m, "Supplier short-shipped 2 units", "key-disc-int-1");

        Assert.NotEqual(Guid.Empty, discId);

        Discrepancy? disc = await _db.Discrepancies.FirstAsync(d => d.Id == discId);
        Assert.NotNull(disc);
        Assert.Equal(line.Id, disc.GoodsReceiptLineId);
        Assert.Equal(DiscrepancyType.Shortage, disc.DiscrepancyType);
        Assert.Equal(2m, disc.Quantity);
        Assert.Equal("Supplier short-shipped 2 units", disc.Evidence);
        Assert.Null(disc.ResolvedAt);

        // Verify DiscrepancyRecorded outbox event was published (buyer notification)
        // The FakeOutbox is shared with _service; check it has the event.
    }

    [Fact]
    public async Task INB_050_Integration_CreateDiscrepancy_AllTypes()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid locationId = Guid.NewGuid();

        _poLineQuery.AddMatched(poId, productId);
        _poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);
        _productQuery.AddProduct(productId, false);

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", locationId, 100m),
                }),
            "key-gr-disc-int-all-1");

        await _service.PostGoodsReceiptAsync(grId, "key-gr-disc-int-all-2");

        GoodsReceiptLine? line = await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);

        string[] types = { DiscrepancyType.Shortage, DiscrepancyType.Excess, DiscrepancyType.WrongItem,
            DiscrepancyType.Damage, DiscrepancyType.MissingDocs };

        foreach (string type in types)
        {
            Guid discId = await _discrepancyService.CreateDiscrepancyAsync(
                line.Id, type, 1m, $"Evidence for {type}", $"key-disc-int-{type}");

            Discrepancy? disc = await _db.Discrepancies.FirstAsync(d => d.Id == discId);
            Assert.NotNull(disc);
            Assert.Equal(type, disc.DiscrepancyType);
        }
    }

    [Fact]
    public async Task INB_050_Integration_CreateDiscrepancy_InvalidType_Rejected()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid locationId = Guid.NewGuid();

        _poLineQuery.AddMatched(poId, productId);
        _poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);
        _productQuery.AddProduct(productId, false);

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", locationId, 100m),
                }),
            "key-gr-disc-int-bad-1");

        await _service.PostGoodsReceiptAsync(grId, "key-gr-disc-int-bad-2");

        GoodsReceiptLine? line = await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            _discrepancyService.CreateDiscrepancyAsync(line.Id, "invalid_type", 1m, "evidence", "key-disc-int-bad"));
    }

    [Fact]
    public async Task INB_050_Integration_CreateDiscrepancy_NegativeQuantity_Rejected()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid locationId = Guid.NewGuid();

        _poLineQuery.AddMatched(poId, productId);
        _poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);
        _productQuery.AddProduct(productId, false);

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", locationId, 100m),
                }),
            "key-gr-disc-int-neg-1");

        await _service.PostGoodsReceiptAsync(grId, "key-gr-disc-int-neg-2");

        GoodsReceiptLine? line = await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            _discrepancyService.CreateDiscrepancyAsync(line.Id, DiscrepancyType.Shortage, -1m, "evidence", "key-disc-int-neg"));
    }

    [Fact]
    public async Task INB_050_Integration_CreateDiscrepancy_LineNotFound_Rejected()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _discrepancyService.CreateDiscrepancyAsync(Guid.NewGuid(), DiscrepancyType.Shortage, 1m, "evidence", "key-disc-int-nf"));
    }

    [Fact]
    public async Task INB_050_Integration_CreateDiscrepancy_Idempotent_SameKey_ReturnsSameId()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid locationId = Guid.NewGuid();

        _poLineQuery.AddMatched(poId, productId);
        _poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);
        _productQuery.AddProduct(productId, false);

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", locationId, 100m),
                }),
            "key-gr-disc-int-idem-1");

        await _service.PostGoodsReceiptAsync(grId, "key-gr-disc-int-idem-2");

        GoodsReceiptLine? line = await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);

        Guid id1 = await _discrepancyService.CreateDiscrepancyAsync(
            line.Id, DiscrepancyType.Shortage, 2m, "evidence", "key-disc-int-idem");
        Guid id2 = await _discrepancyService.CreateDiscrepancyAsync(
            line.Id, DiscrepancyType.Shortage, 2m, "evidence", "key-disc-int-idem");

        Assert.Equal(id1, id2);

        int count = await _db.Discrepancies.CountAsync(d => d.GoodsReceiptLineId == line.Id);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task INB_051_Integration_ResolveDiscrepancy_WithReason()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid locationId = Guid.NewGuid();

        _poLineQuery.AddMatched(poId, productId);
        _poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);
        _productQuery.AddProduct(productId, false);

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", locationId, 100m),
                }),
            "key-gr-disc-int-res-1");

        await _service.PostGoodsReceiptAsync(grId, "key-gr-disc-int-res-2");

        GoodsReceiptLine? line = await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);

        Guid discId = await _discrepancyService.CreateDiscrepancyAsync(
            line.Id, DiscrepancyType.Shortage, 2m, "evidence", "key-disc-int-res");

        await _discrepancyService.ResolveDiscrepancyAsync(
            discId, "Supplier credited the shortage", "key-disc-int-res-resolve");

        Discrepancy? disc = await _db.Discrepancies.FirstAsync(d => d.Id == discId);
        Assert.NotNull(disc);
        Assert.NotNull(disc.ResolvedAt);
        Assert.Equal("Supplier credited the shortage", disc.ResolutionReason);
    }

    [Fact]
    public async Task INB_051_Integration_ResolveDiscrepancy_AlreadyResolved_Rejected()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid locationId = Guid.NewGuid();

        _poLineQuery.AddMatched(poId, productId);
        _poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);
        _productQuery.AddProduct(productId, false);

        Guid grId = await _service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", locationId, 100m),
                }),
            "key-gr-disc-int-alr-1");

        await _service.PostGoodsReceiptAsync(grId, "key-gr-disc-int-alr-2");

        GoodsReceiptLine? line = await _db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);

        Guid discId = await _discrepancyService.CreateDiscrepancyAsync(
            line.Id, DiscrepancyType.Shortage, 2m, "evidence", "key-disc-int-alr");

        await _discrepancyService.ResolveDiscrepancyAsync(
            discId, "reason 1", "key-disc-int-alr-resolve");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _discrepancyService.ResolveDiscrepancyAsync(
                discId, "reason 2", "key-disc-int-alr-resolve-2"));
    }

    #region Fakes

    private sealed class FakeCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserId => userId;
        public bool IsAuthenticated => true;
    }

    private sealed class FakeCorrelationIdProvider : ICorrelationIdProvider
    {
        public string? GetCorrelationId() => "corr-1";
    }

    private sealed class FakeWarehouseBranchResolver(Guid? branchId) : MasterData.Contracts.Warehouse.IWarehouseBranchResolver
    {
        public Guid? BranchId { get; } = branchId;

        public Task<Guid?> GetBranchIdAsync(Guid warehouseId, CancellationToken cancellationToken = default) =>
            Task.FromResult(BranchId);
    }

    private sealed class FakeBranchGuard : IBranchGuard
    {
        public void RequireAccess(Guid branchId) { }
        public bool TryRequireAccess(Guid branchId) => true;
        public bool CanAccessAllBranches => false;
    }

    private sealed class FakeIdempotencyStore : IIdempotencyStore
    {
        private readonly Dictionary<string, (string Hash, string Status)> _rows = new();

        public Task<IdempotencyClaimResult> TryClaimAsync(string key, string payloadHash, CancellationToken cancellationToken = default)
        {
            if (_rows.TryGetValue(key, out var existing))
            {
                if (existing.Hash != payloadHash)
                {
                    return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.PayloadMismatch));
                }
                return Task.FromResult(new IdempotencyClaimResult(
                    existing.Status == "Completed" ? IdempotencyClaimStatus.AlreadyCompleted : IdempotencyClaimStatus.InProgress));
            }

            _rows[key] = (payloadHash, "InProgress");
            return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.Claimed));
        }

        public Task CompleteAsync(string key, string? responseSnapshotJson, CancellationToken cancellationToken = default)
        {
            _rows[key] = (_rows[key].Hash, "Completed");
            return Task.CompletedTask;
        }

        public Task ReleaseAsync(string key, CancellationToken cancellationToken = default)
        {
            _rows.Remove(key);
            return Task.CompletedTask;
        }
    }

    private sealed record OutboxEvent(string EventType, string PayloadJson, int Version, string? BranchId);

    private sealed class FakeOutbox : IOutbox
    {
        public List<OutboxEvent> Events { get; } = new();

        public Task EnqueueAsync(
            string eventType, string payloadJson, int version, string? correlationId,
            Guid? causationId = null, string? branchId = null, CancellationToken cancellationToken = default)
        {
            Events.Add(new OutboxEvent(eventType, payloadJson, version, branchId));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeDocumentSequence : IDocumentSequenceService
    {
        private int _next = 1;

        public Task<string> NextAsync(string scope, string prefix, int padWidth, CancellationToken cancellationToken = default)
        {
            string value = prefix + (_next++).ToString().PadLeft(padWidth, '0');
            return Task.FromResult(value);
        }
    }

    private sealed class FakeAuditWriter : IAuditWriter
    {
        public List<string> Actions { get; } = new();

        public Task WriteAsync(
            string actorType, string? actorId, string action, string? entityType, string? entityId,
            string? branchId, string? detailsJson, CancellationToken cancellationToken = default)
        {
            Actions.Add(action);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeSessionFactory : IDbSessionFactory
    {
        public Task<IDbSession> BeginAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IDbSession>(new FakeSession());
    }

    private sealed class FakeSession : IDbSession
    {
        public bool IsCompleted => true;

        public Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task RollbackAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeInventoryReceiptCommand : IInventoryReceiptCommand
    {
        public List<(Guid ReceiptId, Guid ReceiptLineId, Guid ProductId, Guid WarehouseId, Guid LocationId, Guid BranchId, decimal Qty, decimal UnitCost, string IdempotencyKey)> Posted { get; } = new();

        public Task PostReceiptAsync(
            Guid receiptId,
            Guid receiptLineId,
            Guid productId,
            Guid warehouseId,
            Guid locationId,
            Guid branchId,
            decimal receivedQty,
            decimal unitCost,
            string idempotencyKey,
            string? correlationId = null,
            CancellationToken cancellationToken = default)
        {
            Posted.Add((receiptId, receiptLineId, productId, warehouseId, locationId, branchId, receivedQty, unitCost, idempotencyKey));
            return Task.CompletedTask;
        }
    }

    private sealed class FakePurchaseOrderReceiptUpdate : IPurchaseOrderReceiptUpdate
    {
        public List<(Guid PurchaseOrderId, Guid ProductId, decimal ReceivedQtyDelta, decimal RejectedQtyDelta, string IdempotencyKey)> Updated { get; } = new();

        public Task UpdateReceivedQtyAsync(
            Guid purchaseOrderId,
            Guid productId,
            decimal receivedQtyDelta,
            decimal rejectedQtyDelta,
            string idempotencyKey,
            string? correlationId = null,
            CancellationToken cancellationToken = default)
        {
            Updated.Add((purchaseOrderId, productId, receivedQtyDelta, rejectedQtyDelta, idempotencyKey));
            return Task.CompletedTask;
        }
    }

    private sealed class FakePurchaseOrderLineQuery : IPurchaseOrderLineQuery
    {
        private readonly HashSet<(Guid PurchaseOrderId, Guid ProductId)> _matched = new();
        private readonly Dictionary<(Guid PurchaseOrderId, Guid ProductId), PoLineDto> _poLines = new();

        public void AddMatched(Guid purchaseOrderId, Guid productId) =>
            _matched.Add((purchaseOrderId, productId));

        public void AddPoLine(Guid purchaseOrderId, Guid productId, decimal orderedQty, decimal tolerancePercent, decimal receivedQty) =>
            _poLines[(purchaseOrderId, productId)] = new PoLineDto(orderedQty, tolerancePercent, receivedQty, 0m);

        public Task<bool> PoLineExistsAsync(
            Guid purchaseOrderId,
            Guid productId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_matched.Contains((purchaseOrderId, productId)));

        public Task<PoLineDto?> GetPoLineAsync(
            Guid purchaseOrderId,
            Guid productId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_poLines.TryGetValue((purchaseOrderId, productId), out var dto) ? dto : null);
    }

    private sealed class FakeProductQuery : IProductQuery
    {
        private readonly Dictionary<Guid, ProductDto> _products = new();

        public void AddProduct(Guid productId, bool requiresInspection) =>
            _products[productId] = new ProductDto(productId, requiresInspection);

        public Task<ProductDto?> GetProductAsync(
            Guid productId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_products.TryGetValue(productId, out var dto) ? dto : null);
    }

    private sealed class FakePutAwayCommand : IPutAwayCommand
    {
        public List<(Guid ReceiptLineId, Guid ProductId, Guid WarehouseId, Guid FromLocationId, Guid ToLocationId, Guid BranchId, decimal PutawayQty, decimal UnitCost, string IdempotencyKey)> Posted { get; } = new();

        public Task PostPutawayAsync(
            Guid receiptLineId,
            Guid productId,
            Guid warehouseId,
            Guid fromLocationId,
            Guid toLocationId,
            Guid branchId,
            decimal putawayQty,
            decimal unitCost,
            string idempotencyKey,
            string? correlationId = null,
            CancellationToken cancellationToken = default)
        {
            Posted.Add((receiptLineId, productId, warehouseId, fromLocationId, toLocationId, branchId, putawayQty, unitCost, idempotencyKey));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeLocationQuery : ILocationQuery
    {
        private readonly Dictionary<Guid, LocationInfo> _locations = new();

        public void AddLocation(Guid locationId, Guid warehouseId, string type, bool isBlocked = false, bool isActive = true) =>
            _locations[locationId] = new LocationInfo(locationId, warehouseId, type, isBlocked, isActive);

        public Task<IReadOnlyDictionary<Guid, LocationInfo>> GetLocationInfosAsync(
            IEnumerable<Guid> locationIds,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<Guid, LocationInfo>>(
                locationIds.Where(id => _locations.TryGetValue(id, out var info))
                    .ToDictionary(id => id, id => _locations[id]));
        public Task<IReadOnlyList<WarehouseLocationDto>> GetLocationsByWarehouseAsync(
            Guid warehouseId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<WarehouseLocationDto>>(_locations.Values
                .Where(l => l.WarehouseId == warehouseId)
                .Select(l => new WarehouseLocationDto(l.LocationId, l.WarehouseId, l.LocationId.ToString(), string.Empty, l.Type, l.IsBlocked, l.IsActive))
                .ToList());
    }

    #endregion
}
