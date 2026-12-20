using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.Inbound.Contracts.Receipt;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Procurement.Contracts.Receipt;

namespace SupplyForge.Finance.UnitTests;

/// <summary>
/// Unit tests for ThreeWayMatchService (B2: FIN-003).
/// Uses the EF InMemory provider and mocks the cross-module query contracts.
/// Requirement IDs are included in every test name (NFR-051).
/// </summary>
public sealed class ThreeWayMatchServiceTests
{
    private static FinanceDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<FinanceDbContext>()
            .UseInMemoryDatabase($"finance-threeway-{Guid.NewGuid():N}")
            .Options;
        return new FinanceDbContext(options, SystemBranchScope.Create());
    }

    private static SupplierInvoice MakeInvoice(
        Guid id,
        Guid branchId,
        Guid? poId = null,
        SupplierInvoiceStatus status = SupplierInvoiceStatus.Draft,
        SupplierInvoiceLine? line = null)
    {
        var invoice = new SupplierInvoice
        {
            Id = id,
            SupplierId = Guid.NewGuid(),
            InvoiceNumber = "INV-001",
            InvoiceDate = DateTimeOffset.UtcNow,
            DueDate = DateTimeOffset.UtcNow.AddDays(30),
            TaxAmount = 10.00m,
            TotalAmount = 100.00m,
            BranchId = branchId,
            Status = status,
            PoId = poId,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        if (line != null)
            invoice.Lines.Add(line);
        return invoice;
    }

    private static SupplierInvoiceLine MakeLine(
        Guid id,
        Guid invoiceId,
        Guid productId,
        decimal qty,
        decimal unitPrice,
        InvoiceLineMatchStatus matchStatus = InvoiceLineMatchStatus.Unmatched)
    {
        return new SupplierInvoiceLine
        {
            Id = id,
            InvoiceId = invoiceId,
            ProductId = productId,
            Qty = qty,
            UnitPrice = unitPrice,
            MatchStatus = matchStatus,
        };
    }

    private sealed class FakePoLineQuery : IPurchaseOrderLineQuery
    {
        private readonly Dictionary<(Guid poId, Guid productId), PoLineDto> _lines = new();
        public Task<PoLineDto?> GetPoLineAsync(Guid purchaseOrderId, Guid productId, CancellationToken cancellationToken = default)
        {
            _lines.TryGetValue((purchaseOrderId, productId), out var dto);
            return Task.FromResult(dto);
        }
        public Task<bool> PoLineExistsAsync(Guid purchaseOrderId, Guid productId, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(_lines.ContainsKey((purchaseOrderId, productId)));
        }
        public void Add(Guid poId, Guid productId, decimal price, decimal tolerancePercent)
        {
            _lines[(poId, productId)] = new PoLineDto(10m, tolerancePercent, 0m, price);
        }
    }

    private sealed class FakeAcceptedQtyQuery : IAcceptedQtyQuery
    {
        private readonly Dictionary<(Guid poId, Guid productId), decimal> _acceptedQty = new();
        public Task<decimal> GetAcceptedQtyAsync(Guid purchaseOrderId, Guid productId, CancellationToken cancellationToken = default)
        {
            _acceptedQty.TryGetValue((purchaseOrderId, productId), out var qty);
            return Task.FromResult(qty);
        }
        public void Add(Guid poId, Guid productId, decimal acceptedQty) =>
            _acceptedQty[(poId, productId)] = acceptedQty;
    }

    #region FIN-003: Three-way match

    [Fact]
    public async Task FIN_003_MatchInvoice_NotFound_Throws()
    {
        await using var db = NewContext();
        var service = new ThreeWayMatchService(db, new FakePoLineQuery(), new FakeAcceptedQtyQuery());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.MatchInvoiceAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task FIN_003_MatchInvoice_NoPoLink_RemainsDraft()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var invoice = MakeInvoice(Guid.NewGuid(), branchId, poId: null,
            line: MakeLine(Guid.NewGuid(), Guid.Empty, Guid.NewGuid(), 5m, 20m));
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = new ThreeWayMatchService(db, new FakePoLineQuery(), new FakeAcceptedQtyQuery());
        var result = await service.MatchInvoiceAsync(invoice.Id);

        var updated = await db.SupplierInvoices.SingleAsync(i => i.Id == invoice.Id);
        Assert.Equal(SupplierInvoiceStatus.Draft, updated.Status);
        Assert.Equal(InvoiceLineMatchStatus.Unmatched, result.OverallStatus);
        Assert.Single(result.LineDetails);
        Assert.Equal("No purchase order linked to invoice", result.LineDetails[0].MatchReason);
    }

    [Fact]
    public async Task FIN_003_MatchInvoice_NoLines_RemainsDraft()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var invoice = MakeInvoice(Guid.NewGuid(), branchId, poId: Guid.NewGuid());
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = new ThreeWayMatchService(db, new FakePoLineQuery(), new FakeAcceptedQtyQuery());
        var result = await service.MatchInvoiceAsync(invoice.Id);

        var updated = await db.SupplierInvoices.SingleAsync(i => i.Id == invoice.Id);
        Assert.Equal(SupplierInvoiceStatus.Draft, updated.Status);
        Assert.Equal(InvoiceLineMatchStatus.Unmatched, result.OverallStatus);
        Assert.Equal(0, result.LineCount);
    }

    [Fact]
    public async Task FIN_003_MatchInvoice_AllLinesMatch_SetsMatched()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var poId = Guid.NewGuid();
        var productId = Guid.NewGuid();

        var poQuery = new FakePoLineQuery();
        poQuery.Add(poId, productId, price: 20m, tolerancePercent: 10m);

        var acceptedQuery = new FakeAcceptedQtyQuery();
        acceptedQuery.Add(poId, productId, acceptedQty: 5m);

        var line = MakeLine(Guid.NewGuid(), Guid.Empty, productId, qty: 5m, unitPrice: 20m);
        var invoice = MakeInvoice(Guid.NewGuid(), branchId, poId: poId, line: line);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = new ThreeWayMatchService(db, poQuery, acceptedQuery);
        var result = await service.MatchInvoiceAsync(invoice.Id);

        var updated = await db.SupplierInvoices.SingleAsync(i => i.Id == invoice.Id);
        Assert.Equal(SupplierInvoiceStatus.Matched, updated.Status);
        Assert.Equal(InvoiceLineMatchStatus.Matched, result.OverallStatus);
        Assert.Equal(1, result.MatchedLineCount);
        Assert.Equal(0, result.MismatchedLineCount);
        Assert.True(result.LineDetails[0].IsPriceMatch);
        Assert.True(result.LineDetails[0].IsQtyMatch);
    }

    [Fact]
    public async Task FIN_003_MatchInvoice_PriceMismatch_SetsMismatch()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var poId = Guid.NewGuid();
        var productId = Guid.NewGuid();

        var poQuery = new FakePoLineQuery();
        poQuery.Add(poId, productId, price: 20m, tolerancePercent: 10m);

        var acceptedQuery = new FakeAcceptedQtyQuery();
        acceptedQuery.Add(poId, productId, acceptedQty: 5m);

        var line = MakeLine(Guid.NewGuid(), Guid.Empty, productId, qty: 5m, unitPrice: 25m);
        var invoice = MakeInvoice(Guid.NewGuid(), branchId, poId: poId, line: line);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = new ThreeWayMatchService(db, poQuery, acceptedQuery);
        var result = await service.MatchInvoiceAsync(invoice.Id);

        var updated = await db.SupplierInvoices.SingleAsync(i => i.Id == invoice.Id);
        Assert.Equal(SupplierInvoiceStatus.Mismatch, updated.Status);
        Assert.Equal(InvoiceLineMatchStatus.Mismatch, result.OverallStatus);
        Assert.Equal(1, result.MismatchedLineCount);
        Assert.False(result.LineDetails[0].IsPriceMatch);
        Assert.NotNull(result.LineDetails[0].MatchReason);
        Assert.Contains("Price", result.LineDetails[0].MatchReason!);
    }

    [Fact]
    public async Task FIN_003_MatchInvoice_QtyMismatch_SetsMismatch()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var poId = Guid.NewGuid();
        var productId = Guid.NewGuid();

        var poQuery = new FakePoLineQuery();
        poQuery.Add(poId, productId, price: 20m, tolerancePercent: 10m);

        var acceptedQuery = new FakeAcceptedQtyQuery();
        acceptedQuery.Add(poId, productId, acceptedQty: 5m);

        var line = MakeLine(Guid.NewGuid(), Guid.Empty, productId, qty: 8m, unitPrice: 20m);
        var invoice = MakeInvoice(Guid.NewGuid(), branchId, poId: poId, line: line);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = new ThreeWayMatchService(db, poQuery, acceptedQuery);
        var result = await service.MatchInvoiceAsync(invoice.Id);

        var updated = await db.SupplierInvoices.SingleAsync(i => i.Id == invoice.Id);
        Assert.Equal(SupplierInvoiceStatus.Mismatch, updated.Status);
        Assert.Equal(InvoiceLineMatchStatus.Mismatch, result.OverallStatus);
        Assert.Equal(1, result.MismatchedLineCount);
        Assert.False(result.LineDetails[0].IsQtyMatch);
        Assert.Contains("Qty", result.LineDetails[0].MatchReason!);
    }

    [Fact]
    public async Task FIN_003_MatchInvoice_NoPoLineFound_SetsMismatch()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var poId = Guid.NewGuid();
        var productId = Guid.NewGuid();

        var poQuery = new FakePoLineQuery(); // no lines added → null
        var acceptedQuery = new FakeAcceptedQtyQuery();

        var line = MakeLine(Guid.NewGuid(), Guid.Empty, productId, qty: 5m, unitPrice: 20m);
        var invoice = MakeInvoice(Guid.NewGuid(), branchId, poId: poId, line: line);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = new ThreeWayMatchService(db, poQuery, acceptedQuery);
        var result = await service.MatchInvoiceAsync(invoice.Id);

        var updated = await db.SupplierInvoices.SingleAsync(i => i.Id == invoice.Id);
        Assert.Equal(SupplierInvoiceStatus.Mismatch, updated.Status);
        Assert.Equal(InvoiceLineMatchStatus.Mismatch, result.OverallStatus);
        Assert.Contains("No PO line found", result.LineDetails[0].MatchReason!);
    }

    [Fact]
    public async Task FIN_003_MatchInvoice_WithinTolerance_SetsMatched()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var poId = Guid.NewGuid();
        var productId = Guid.NewGuid();

        var poQuery = new FakePoLineQuery();
        poQuery.Add(poId, productId, price: 20m, tolerancePercent: 10m);

        var acceptedQuery = new FakeAcceptedQtyQuery();
        acceptedQuery.Add(poId, productId, acceptedQty: 5m);

        // Invoice price 21.5m within 10% of 20m (tolerance amount = 2m)
        var line = MakeLine(Guid.NewGuid(), Guid.Empty, productId, qty: 5m, unitPrice: 21.5m);
        var invoice = MakeInvoice(Guid.NewGuid(), branchId, poId: poId, line: line);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = new ThreeWayMatchService(db, poQuery, acceptedQuery);
        var result = await service.MatchInvoiceAsync(invoice.Id);

        var updated = await db.SupplierInvoices.SingleAsync(i => i.Id == invoice.Id);
        Assert.Equal(SupplierInvoiceStatus.Matched, updated.Status);
        Assert.Equal(InvoiceLineMatchStatus.Matched, result.OverallStatus);
        Assert.True(result.LineDetails[0].IsPriceMatch);
    }

    #endregion
}
