using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.PlatformCore.Infrastructure.Security;
using System.Threading;

namespace SupplyForge.Finance.IntegrationTests;

/// <summary>
/// Integration tests for SupplierBalanceQueryService (B2: FIN-040).
/// Uses a throwaway SQL Server database per test class — the shared development
/// database is never modified. Requirement IDs are included in every test name
/// (NFR-051).
/// </summary>
public sealed class SupplierBalanceQueryIntegrationTests : IAsyncLifetime
{
    private readonly string _dbName;
    private FinanceDbContext _db = null!;
    private SupplierBalanceQueryService _service = null!;
    private readonly Guid _branchId = Guid.NewGuid();

    public SupplierBalanceQueryIntegrationTests()
    {
        _dbName = ThrowawayDatabase.NewName("FinanceBalance");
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

        _service = new SupplierBalanceQueryService(_db);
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
    public async Task FIN_040_Integration_SupplierBalance_OutstandingBalance_SumsUnpaidInvoices()
    {
        var supplierId = Guid.NewGuid();

        _db.SupplierInvoices.AddRange(
            MakeInvoice(Guid.NewGuid(), supplierId, _branchId, SupplierInvoiceStatus.Draft, 100m,
                DateTimeOffset.UtcNow.AddDays(10)),
            MakeInvoice(Guid.NewGuid(), supplierId, _branchId, SupplierInvoiceStatus.Matched, 250m,
                DateTimeOffset.UtcNow.AddDays(5)),
            MakeInvoice(Guid.NewGuid(), supplierId, _branchId, SupplierInvoiceStatus.Approved, 50m,
                DateTimeOffset.UtcNow.AddDays(-5)));
        await _db.SaveChangesAsync();

        var result = await _service.GetSupplierBalanceAsync(supplierId);

        Assert.Equal(supplierId, result.SupplierId);
        Assert.Equal(400m, result.OutstandingBalance);
    }

    [Fact]
    public async Task FIN_040_Integration_SupplierBalance_ExcludesPaidAndCancelled()
    {
        var supplierId = Guid.NewGuid();

        _db.SupplierInvoices.AddRange(
            MakeInvoice(Guid.NewGuid(), supplierId, _branchId, SupplierInvoiceStatus.Paid, 500m,
                DateTimeOffset.UtcNow.AddDays(-10)),
            MakeInvoice(Guid.NewGuid(), supplierId, _branchId, SupplierInvoiceStatus.Cancelled, 300m,
                DateTimeOffset.UtcNow.AddDays(-10)),
            MakeInvoice(Guid.NewGuid(), supplierId, _branchId, SupplierInvoiceStatus.Draft, 100m,
                DateTimeOffset.UtcNow.AddDays(10)));
        await _db.SaveChangesAsync();

        var result = await _service.GetSupplierBalanceAsync(supplierId);

        Assert.Equal(100m, result.OutstandingBalance);
    }

    [Fact]
    public async Task FIN_040_Integration_SupplierBalance_Aging_MixedBuckets()
    {
        var supplierId = Guid.NewGuid();

        _db.SupplierInvoices.AddRange(
            MakeInvoice(Guid.NewGuid(), supplierId, _branchId, SupplierInvoiceStatus.Draft, 10m,
                DateTimeOffset.UtcNow.AddDays(10)),
            MakeInvoice(Guid.NewGuid(), supplierId, _branchId, SupplierInvoiceStatus.Draft, 20m,
                DateTimeOffset.UtcNow.AddDays(-10)),
            MakeInvoice(Guid.NewGuid(), supplierId, _branchId, SupplierInvoiceStatus.Draft, 30m,
                DateTimeOffset.UtcNow.AddDays(-40)),
            MakeInvoice(Guid.NewGuid(), supplierId, _branchId, SupplierInvoiceStatus.Draft, 40m,
                DateTimeOffset.UtcNow.AddDays(-70)),
            MakeInvoice(Guid.NewGuid(), supplierId, _branchId, SupplierInvoiceStatus.Draft, 50m,
                DateTimeOffset.UtcNow.AddDays(-100)));
        await _db.SaveChangesAsync();

        var result = await _service.GetSupplierBalanceAsync(supplierId);

        Assert.Equal(150m, result.OutstandingBalance);
        Assert.Equal(10m, result.Current);
        Assert.Equal(20m, result.Age1To30);
        Assert.Equal(30m, result.Age31To60);
        Assert.Equal(40m, result.Age61To90);
        Assert.Equal(50m, result.Age90Plus);
    }

    [Fact]
    public async Task FIN_040_Integration_SupplierBalance_GetAll_GroupsBySupplier()
    {
        var supplier1 = Guid.NewGuid();
        var supplier2 = Guid.NewGuid();

        _db.SupplierInvoices.AddRange(
            MakeInvoice(Guid.NewGuid(), supplier1, _branchId, SupplierInvoiceStatus.Draft, 100m,
                DateTimeOffset.UtcNow.AddDays(10)),
            MakeInvoice(Guid.NewGuid(), supplier2, _branchId, SupplierInvoiceStatus.Draft, 250m,
                DateTimeOffset.UtcNow.AddDays(10)));
        await _db.SaveChangesAsync();

        var results = await _service.GetAllSupplierBalancesAsync();

        Assert.Equal(2, results.Count);
        Assert.Single(results, r => r.SupplierId == supplier1 && r.OutstandingBalance == 100m);
        Assert.Single(results, r => r.SupplierId == supplier2 && r.OutstandingBalance == 250m);
    }

    [Fact]
    public async Task FIN_040_Integration_SupplierBalance_AsOfDate_AffectsAging()
    {
        var supplierId = Guid.NewGuid();

        // Invoice due 20 days ago
        _db.SupplierInvoices.Add(MakeInvoice(
            Guid.NewGuid(), supplierId, _branchId, SupplierInvoiceStatus.Draft, 100m,
            DateTimeOffset.UtcNow.AddDays(-20)));
        await _db.SaveChangesAsync();

        // As-of = now → 20 days overdue → 1-30 bucket
        var nowResult = await _service.GetSupplierBalanceAsync(supplierId, DateTimeOffset.UtcNow);
        Assert.Equal(100m, nowResult.Age1To30);

        // As-of = due date → current
        var dueDateResult = await _service.GetSupplierBalanceAsync(
            supplierId, DateTimeOffset.UtcNow.AddDays(-20));
        Assert.Equal(100m, dueDateResult.Current);
    }

    private static int _invoiceNumberCounter;

    private static SupplierInvoice MakeInvoice(
        Guid id,
        Guid supplierId,
        Guid branchId,
        SupplierInvoiceStatus status,
        decimal totalAmount,
        DateTimeOffset dueDate)
    {
        var number = $"SUP-BAL-INT-{Interlocked.Increment(ref _invoiceNumberCounter):D6}";
        return new SupplierInvoice
        {
            Id = id,
            SupplierId = supplierId,
            InvoiceNumber = number,
            InvoiceDate = DateTimeOffset.UtcNow.AddDays(-30),
            DueDate = dueDate,
            TaxAmount = 10.00m,
            TotalAmount = totalAmount,
            BranchId = branchId,
            Status = status,
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-30),
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        };
    }
}
