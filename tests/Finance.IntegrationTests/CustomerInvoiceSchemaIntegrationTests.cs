using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Security;

namespace SupplyForge.Finance.IntegrationTests;

/// <summary>
/// Integration tests for the FIN-020 INC1 schema (CustomerInvoice,
/// CustomerInvoiceLine, InvoiceGenerationLine, CustomerPaymentAllocation,
/// and the Succeeded⇒CustomerInvoiceId CHECK). Uses a throwaway SQL Server
/// database per test class — the shared development database is never
/// modified. Requirement IDs are included in every test name (NFR-051).
/// </summary>
public sealed class CustomerInvoiceSchemaIntegrationTests : IAsyncLifetime
{
    private readonly string _dbName;

    public CustomerInvoiceSchemaIntegrationTests()
    {
        _dbName = ThrowawayDatabase.NewName("Finance");
    }

    public async Task InitializeAsync()
    {
        try
        {
            await ThrowawayDatabase.CreateAsync(_dbName);
            await using var db = NewDb();
            await db.Database.MigrateAsync();
        }
        catch
        {
            // xUnit does not call DisposeAsync when InitializeAsync throws:
            // drop the half-created throwaway database here instead.
            await ThrowawayDatabase.CleanupAfterFailedInitializeAsync(_dbName);
            throw;
        }
    }

    public Task DisposeAsync() => ThrowawayDatabase.DropAsync(_dbName);

    private FinanceDbContext NewDb() =>
        new(ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());

    private static CustomerInvoice NewInvoice(Guid dispatchId, string invoiceNumber, Guid branchId) => new()
    {
        Id = Guid.NewGuid(),
        InvoiceNumber = invoiceNumber,
        DispatchId = dispatchId,
        SalesOrderId = Guid.NewGuid(),
        BranchId = branchId,
        CustomerId = Guid.NewGuid(),
        InvoiceDate = DateTimeOffset.UtcNow,
        DueDate = DateTimeOffset.UtcNow.AddDays(30),
        Subtotal = 100m,
        TaxAmount = 8m,
        ShippingAmount = 0m,
        TotalAmount = 108m,
        Status = CustomerInvoiceStatus.Issued,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        RowVersion = new byte[8],
    };

    private static InvoiceGeneration NewGeneration(
        InvoiceGenerationStatus status, Guid? customerInvoiceId, Guid branchId) => new()
        {
            Id = Guid.NewGuid(),
            DispatchId = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = branchId,
            CustomerId = Guid.NewGuid(),
            Status = status,
            CustomerInvoiceId = customerInvoiceId,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        };

    [Fact]
    public async Task FIN_027_Integration_SucceededWithoutCustomerInvoice_RejectedByCheck()
    {
        await using var db = NewDb();
        db.InvoiceGenerations.Add(NewGeneration(
            InvoiceGenerationStatus.Succeeded, null, Guid.NewGuid()));

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task FIN_027_Integration_SucceededWithCustomerInvoiceId_Accepted()
    {
        await using var db = NewDb();
        var generation = NewGeneration(
            InvoiceGenerationStatus.Succeeded, Guid.NewGuid(), Guid.NewGuid());
        db.InvoiceGenerations.Add(generation);
        await db.SaveChangesAsync();

        var saved = await db.InvoiceGenerations.AsNoTracking()
            .SingleAsync(g => g.Id == generation.Id);
        Assert.Equal(InvoiceGenerationStatus.Succeeded, saved.Status);
        Assert.Equal(generation.CustomerInvoiceId, saved.CustomerInvoiceId);
    }

    [Fact]
    public async Task FIN_028_Integration_SecondInvoiceForSameDispatch_Rejected()
    {
        await using var db = NewDb();
        var branchId = Guid.NewGuid();
        var dispatchId = Guid.NewGuid();
        db.CustomerInvoices.Add(NewInvoice(dispatchId, "INV-00000001", branchId));
        await db.SaveChangesAsync();

        db.CustomerInvoices.Add(NewInvoice(dispatchId, "INV-00000002", branchId));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task FIN_028_Integration_DuplicateInvoiceNumber_Rejected()
    {
        await using var db = NewDb();
        var branchId = Guid.NewGuid();
        db.CustomerInvoices.Add(NewInvoice(Guid.NewGuid(), "INV-00000003", branchId));
        await db.SaveChangesAsync();

        db.CustomerInvoices.Add(NewInvoice(Guid.NewGuid(), "INV-00000003", branchId));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task FIN_022_Integration_CustomerInvoiceInvalidStatus_RejectedByCheck()
    {
        await using var db = NewDb();
        var invoice = NewInvoice(Guid.NewGuid(), "INV-00000004", Guid.NewGuid());
        invoice.Status = (CustomerInvoiceStatus)999;
        db.CustomerInvoices.Add(invoice);

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task FIN_021_Integration_CustomerInvoiceWithLine_RoundTrips()
    {
        await using var db = NewDb();
        var invoice = NewInvoice(Guid.NewGuid(), "INV-00000005", Guid.NewGuid());
        var lineId = Guid.NewGuid();
        invoice.Lines.Add(new CustomerInvoiceLine
        {
            Id = lineId,
            SalesOrderLineId = Guid.NewGuid(),
            ProductId = Guid.NewGuid(),
            Qty = 2m,
            UnitPrice = 50m,
            Discount = 0m,
            TaxRate = 8m,
            NetAmount = 100m,
            TaxAmount = 8m,
            TotalAmount = 108m,
            RowVersion = new byte[8],
        });
        db.CustomerInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var saved = await db.CustomerInvoices.AsNoTracking()
            .Include(i => i.Lines)
            .SingleAsync(i => i.Id == invoice.Id);
        var line = Assert.Single(saved.Lines);
        Assert.Equal(lineId, line.Id);
        Assert.Equal(50m, line.UnitPrice);
        Assert.Equal(8m, line.TaxRate);
        Assert.Equal(100m, line.NetAmount);
        Assert.Equal(8m, line.TaxAmount);
        Assert.Equal(108m, line.TotalAmount);
    }

    [Fact]
    public async Task FIN_020_Integration_InvoiceGenerationLine_RoundTripsSnapshot()
    {
        await using var db = NewDb();
        var generation = NewGeneration(
            InvoiceGenerationStatus.NotStarted, null, Guid.NewGuid());
        var snapshotLineId = Guid.NewGuid();
        var salesOrderLineId = Guid.NewGuid();
        db.InvoiceGenerations.Add(generation);
        db.InvoiceGenerationLines.Add(new InvoiceGenerationLine
        {
            Id = snapshotLineId,
            InvoiceGenerationId = generation.Id,
            SalesOrderLineId = salesOrderLineId,
            ProductId = Guid.NewGuid(),
            Qty = 3m,
            UnitPrice = 25m,
            Discount = 0m,
            TaxRate = 8m,
            RowVersion = new byte[8],
        });
        await db.SaveChangesAsync();

        var saved = await db.InvoiceGenerationLines.AsNoTracking()
            .SingleAsync(l => l.Id == snapshotLineId);
        Assert.Equal(generation.Id, saved.InvoiceGenerationId);
        Assert.Equal(salesOrderLineId, saved.SalesOrderLineId);
        Assert.Equal(3m, saved.Qty);
        Assert.Equal(25m, saved.UnitPrice);
        Assert.Equal(8m, saved.TaxRate);
    }

    [Fact]
    public async Task FIN_030_Integration_CustomerPaymentAllocation_RoundTrips()
    {
        await using var db = NewDb();
        var branchId = Guid.NewGuid();
        var invoice = NewInvoice(Guid.NewGuid(), "INV-00000006", branchId);
        var payment = new CustomerPayment
        {
            Id = Guid.NewGuid(),
            CustomerId = invoice.CustomerId,
            PaymentDate = DateTimeOffset.UtcNow,
            Method = "Transfer",
            Reference = "PAY-1",
            Amount = 108m,
            RecordingBranchId = branchId,
            Status = CustomerPaymentStatus.Recorded,
            IdempotencyKey = $"test-{Guid.NewGuid():N}",
            UnallocatedAmount = 108m,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        };
        var allocationId = Guid.NewGuid();
        db.CustomerInvoices.Add(invoice);
        db.CustomerPayments.Add(payment);
        db.CustomerPaymentAllocations.Add(new CustomerPaymentAllocation
        {
            Id = allocationId,
            PaymentId = payment.Id,
            CustomerInvoiceId = invoice.Id,
            RecordingBranchId = branchId,
            InvoiceBranchId = branchId,
            Amount = 50m,
            AllocatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        });
        await db.SaveChangesAsync();

        var saved = await db.CustomerPaymentAllocations.AsNoTracking()
            .SingleAsync(a => a.Id == allocationId);
        Assert.Equal(payment.Id, saved.PaymentId);
        Assert.Equal(invoice.Id, saved.CustomerInvoiceId);
        Assert.Equal(50m, saved.Amount);
    }
}
