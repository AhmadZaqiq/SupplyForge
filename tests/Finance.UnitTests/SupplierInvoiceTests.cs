using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Security;

namespace SupplyForge.Finance.UnitTests;

/// <summary>
/// Unit tests for SupplierInvoice entity (B2: FIN-001, FIN-002).
/// Uses the EF InMemory provider. Requirement IDs are included in every
/// test name (NFR-051).
/// </summary>
public sealed class SupplierInvoiceTests
{
    private static FinanceDbContext NewSystemContext()
    {
        var options = new DbContextOptionsBuilder<FinanceDbContext>()
            .UseInMemoryDatabase($"finance-supplier-invoice-{Guid.NewGuid():N}")
            .Options;
        return new FinanceDbContext(options, SystemBranchScope.Create());
    }

    private static SupplierInvoice MakeInvoice(
        Guid? id = null,
        Guid? supplierId = null,
        string invoiceNumber = "INV-001",
        SupplierInvoiceStatus status = SupplierInvoiceStatus.Draft,
        Guid? branchId = null)
    {
        return new SupplierInvoice
        {
            Id = id ?? Guid.NewGuid(),
            SupplierId = supplierId ?? Guid.NewGuid(),
            InvoiceNumber = invoiceNumber,
            InvoiceDate = DateTimeOffset.UtcNow,
            DueDate = DateTimeOffset.UtcNow.AddDays(30),
            TaxAmount = 10.00m,
            TotalAmount = 100.00m,
            BranchId = branchId ?? Guid.NewGuid(),
            Status = status,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
    }

    #region FIN-001: Supplier invoice record

    [Fact]
    public async Task FIN_001_SupplierInvoice_CanCreateAndSave()
    {
        await using var db = NewSystemContext();
        var invoice = MakeInvoice();
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var saved = await db.SupplierInvoices.SingleAsync();
        Assert.Equal(invoice.Id, saved.Id);
        Assert.Equal(invoice.SupplierId, saved.SupplierId);
        Assert.Equal(invoice.InvoiceNumber, saved.InvoiceNumber);
        Assert.Equal(invoice.TotalAmount, saved.TotalAmount);
        Assert.Equal(SupplierInvoiceStatus.Draft, saved.Status);
    }

    [Fact]
    public async Task FIN_001_SupplierInvoice_DefaultStatusIsDraft()
    {
        await using var db = NewSystemContext();
        var invoice = new SupplierInvoice
        {
            Id = Guid.NewGuid(),
            SupplierId = Guid.NewGuid(),
            InvoiceNumber = "INV-002",
            InvoiceDate = DateTimeOffset.UtcNow,
            DueDate = DateTimeOffset.UtcNow.AddDays(30),
            TaxAmount = 5.00m,
            TotalAmount = 50.00m,
            BranchId = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var saved = await db.SupplierInvoices.SingleAsync();
        Assert.Equal(SupplierInvoiceStatus.Draft, saved.Status);
    }

    [Fact]
    public async Task FIN_001_SupplierInvoice_CanTransitionToMatched()
    {
        await using var db = NewSystemContext();
        var invoice = MakeInvoice(status: SupplierInvoiceStatus.Draft);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var saved = await db.SupplierInvoices.SingleAsync();
        saved.Status = SupplierInvoiceStatus.Matched;
        await db.SaveChangesAsync();

        var updated = await db.SupplierInvoices.SingleAsync();
        Assert.Equal(SupplierInvoiceStatus.Matched, updated.Status);
    }

    [Fact]
    public async Task FIN_001_SupplierInvoice_CanTransitionToApproved()
    {
        await using var db = NewSystemContext();
        var invoice = MakeInvoice(status: SupplierInvoiceStatus.Matched);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var saved = await db.SupplierInvoices.SingleAsync();
        saved.Status = SupplierInvoiceStatus.Approved;
        await db.SaveChangesAsync();

        var updated = await db.SupplierInvoices.SingleAsync();
        Assert.Equal(SupplierInvoiceStatus.Approved, updated.Status);
    }

    [Fact]
    public async Task FIN_001_SupplierInvoice_CanTransitionToPaid()
    {
        await using var db = NewSystemContext();
        var invoice = MakeInvoice(status: SupplierInvoiceStatus.Approved);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var saved = await db.SupplierInvoices.SingleAsync();
        saved.Status = SupplierInvoiceStatus.Paid;
        await db.SaveChangesAsync();

        var updated = await db.SupplierInvoices.SingleAsync();
        Assert.Equal(SupplierInvoiceStatus.Paid, updated.Status);
    }

    #endregion

    #region SupplierInvoiceLine

    [Fact]
    public async Task FIN_001_SupplierInvoiceLine_CanCreateAndLink()
    {
        await using var db = NewSystemContext();
        var invoice = MakeInvoice();
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var line = new SupplierInvoiceLine
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            ProductId = Guid.NewGuid(),
            Qty = 5.00m,
            UnitPrice = 20.00m,
            Discount = 0.00m,
            Tax = 10.00m,
            LineTotal = 100.00m,
        };
        db.SupplierInvoiceLines.Add(line);
        await db.SaveChangesAsync();

        var saved = await db.SupplierInvoiceLines.SingleAsync();
        Assert.Equal(invoice.Id, saved.InvoiceId);
        Assert.Equal(5.00m, saved.Qty);
        Assert.Equal(100.00m, saved.LineTotal);
    }

    #endregion
}
