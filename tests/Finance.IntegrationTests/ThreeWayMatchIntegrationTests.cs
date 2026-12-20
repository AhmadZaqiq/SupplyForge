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

namespace SupplyForge.Finance.IntegrationTests;

/// <summary>
/// Integration tests for ThreeWayMatchService (B2: FIN-003).
/// Uses a throwaway SQL Server database per test class — the shared development
/// database is never modified. Cross-module query contracts are mocked
/// (in-memory fakes); Finance never reads Procurement or Inbound tables directly.
/// Requirement IDs are included in every test name (NFR-051).
/// </summary>
public sealed class ThreeWayMatchIntegrationTests : IAsyncLifetime
{
    private readonly string _dbName;
    private FinanceDbContext _db = null!;
    private ThreeWayMatchService _service = null!;
    private readonly FakePoLineQuery _poQuery = new();
    private readonly FakeAcceptedQtyQuery _acceptedQtyQuery = new();

    public ThreeWayMatchIntegrationTests()
    {
        _dbName = ThrowawayDatabase.NewName("FinanceThreeway");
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
        _db = new FinanceDbContext(ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());
        await _db.Database.MigrateAsync();

        _service = new ThreeWayMatchService(_db, _poQuery, _acceptedQtyQuery);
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
    public async Task FIN_003_Integration_MatchInvoice_NotFound_Throws()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.MatchInvoiceAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task FIN_003_Integration_MatchInvoice_NoPoLink_RemainsDraft()
    {
        var branchId = Guid.NewGuid();
        var invoice = new SupplierInvoice
        {
            Id = Guid.NewGuid(),
            SupplierId = Guid.NewGuid(),
            InvoiceNumber = "SUP-THREE-001",
            InvoiceDate = DateTimeOffset.UtcNow,
            DueDate = DateTimeOffset.UtcNow.AddDays(30),
            TaxAmount = 10.00m,
            TotalAmount = 100.00m,
            BranchId = branchId,
            Status = SupplierInvoiceStatus.Draft,
            PoId = null,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        };
        invoice.Lines.Add(new SupplierInvoiceLine
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            ProductId = Guid.NewGuid(),
            Qty = 5m,
            UnitPrice = 20m,
        });
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var result = await _service.MatchInvoiceAsync(invoice.Id);

        var updated = await _db.SupplierInvoices.SingleAsync(i => i.Id == invoice.Id);
        Assert.Equal(SupplierInvoiceStatus.Draft, updated.Status);
        Assert.Equal(InvoiceLineMatchStatus.Unmatched, result.OverallStatus);
        Assert.Equal("No purchase order linked to invoice", result.LineDetails[0].MatchReason);
    }

    [Fact]
    public async Task FIN_003_Integration_MatchInvoice_AllLinesMatch_SetsMatched()
    {
        var branchId = Guid.NewGuid();
        var poId = Guid.NewGuid();
        var productId = Guid.NewGuid();

        _poQuery.Add(poId, productId, price: 20m, tolerancePercent: 10m);
        _acceptedQtyQuery.Add(poId, productId, acceptedQty: 5m);

        var invoice = new SupplierInvoice
        {
            Id = Guid.NewGuid(),
            SupplierId = Guid.NewGuid(),
            InvoiceNumber = "SUP-THREE-002",
            InvoiceDate = DateTimeOffset.UtcNow,
            DueDate = DateTimeOffset.UtcNow.AddDays(30),
            TaxAmount = 10.00m,
            TotalAmount = 100.00m,
            BranchId = branchId,
            Status = SupplierInvoiceStatus.Draft,
            PoId = poId,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        };
        invoice.Lines.Add(new SupplierInvoiceLine
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            ProductId = productId,
            Qty = 5m,
            UnitPrice = 20m,
        });
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var result = await _service.MatchInvoiceAsync(invoice.Id);

        var updated = await _db.SupplierInvoices.SingleAsync(i => i.Id == invoice.Id);
        Assert.Equal(SupplierInvoiceStatus.Matched, updated.Status);
        Assert.Equal(InvoiceLineMatchStatus.Matched, result.OverallStatus);
        Assert.Equal(1, result.MatchedLineCount);
        Assert.Equal(0, result.MismatchedLineCount);
        Assert.True(result.LineDetails[0].IsPriceMatch);
        Assert.True(result.LineDetails[0].IsQtyMatch);
    }

    [Fact]
    public async Task FIN_003_Integration_MatchInvoice_PriceMismatch_SetsMismatch()
    {
        var branchId = Guid.NewGuid();
        var poId = Guid.NewGuid();
        var productId = Guid.NewGuid();

        _poQuery.Add(poId, productId, price: 20m, tolerancePercent: 10m);
        _acceptedQtyQuery.Add(poId, productId, acceptedQty: 5m);

        var invoice = new SupplierInvoice
        {
            Id = Guid.NewGuid(),
            SupplierId = Guid.NewGuid(),
            InvoiceNumber = "SUP-THREE-003",
            InvoiceDate = DateTimeOffset.UtcNow,
            DueDate = DateTimeOffset.UtcNow.AddDays(30),
            TaxAmount = 10.00m,
            TotalAmount = 100.00m,
            BranchId = branchId,
            Status = SupplierInvoiceStatus.Draft,
            PoId = poId,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        };
        invoice.Lines.Add(new SupplierInvoiceLine
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            ProductId = productId,
            Qty = 5m,
            UnitPrice = 25m,
        });
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var result = await _service.MatchInvoiceAsync(invoice.Id);

        var updated = await _db.SupplierInvoices.SingleAsync(i => i.Id == invoice.Id);
        Assert.Equal(SupplierInvoiceStatus.Mismatch, updated.Status);
        Assert.Equal(InvoiceLineMatchStatus.Mismatch, result.OverallStatus);
        Assert.Equal(1, result.MismatchedLineCount);
        Assert.False(result.LineDetails[0].IsPriceMatch);
        Assert.Contains("Price", result.LineDetails[0].MatchReason!);
    }

    [Fact]
    public async Task FIN_003_Integration_MatchInvoice_NoPoLineFound_SetsMismatch()
    {
        var branchId = Guid.NewGuid();
        var poId = Guid.NewGuid();
        var productId = Guid.NewGuid();

        var invoice = new SupplierInvoice
        {
            Id = Guid.NewGuid(),
            SupplierId = Guid.NewGuid(),
            InvoiceNumber = "SUP-THREE-004",
            InvoiceDate = DateTimeOffset.UtcNow,
            DueDate = DateTimeOffset.UtcNow.AddDays(30),
            TaxAmount = 10.00m,
            TotalAmount = 100.00m,
            BranchId = branchId,
            Status = SupplierInvoiceStatus.Draft,
            PoId = poId,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        };
        invoice.Lines.Add(new SupplierInvoiceLine
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            ProductId = productId,
            Qty = 5m,
            UnitPrice = 20m,
        });
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var result = await _service.MatchInvoiceAsync(invoice.Id);

        var updated = await _db.SupplierInvoices.SingleAsync(i => i.Id == invoice.Id);
        Assert.Equal(SupplierInvoiceStatus.Mismatch, updated.Status);
        Assert.Contains("No PO line found", result.LineDetails[0].MatchReason!);
    }

    #region Fakes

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

    #endregion
}
