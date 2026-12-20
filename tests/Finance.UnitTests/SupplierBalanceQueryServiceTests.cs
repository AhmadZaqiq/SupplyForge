using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.PlatformCore.Infrastructure.Security;

namespace SupplyForge.Finance.UnitTests;

/// <summary>
/// Unit tests for SupplierBalanceQueryService (B2: FIN-040).
/// Uses the EF InMemory provider. Requirement IDs are included in every
/// test name (NFR-051).
/// </summary>
public sealed class SupplierBalanceQueryServiceTests
{
    private static FinanceDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<FinanceDbContext>()
            .UseInMemoryDatabase($"finance-balance-{Guid.NewGuid():N}")
            .Options;
        return new FinanceDbContext(options, SystemBranchScope.Create());
    }

    private static SupplierInvoice MakeInvoice(
        Guid id,
        Guid supplierId,
        Guid branchId,
        SupplierInvoiceStatus status,
        decimal totalAmount,
        DateTimeOffset dueDate,
        string invoiceNumber = "SUP-BAL-001")
    {
        return new SupplierInvoice
        {
            Id = id,
            SupplierId = supplierId,
            InvoiceNumber = invoiceNumber,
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

    private static SupplierBalanceQueryService BuildService(FinanceDbContext db) => new(db);

    #region FIN-040: Supplier balance

    [Fact]
    public async Task FIN_040_SupplierBalance_OutstandingBalance_SumsUnpaidInvoices()
    {
        await using var db = NewContext();
        var supplierId = Guid.NewGuid();
        var branchId = Guid.NewGuid();

        db.SupplierInvoices.AddRange(
            MakeInvoice(Guid.NewGuid(), supplierId, branchId, SupplierInvoiceStatus.Draft, 100m,
                DateTimeOffset.UtcNow.AddDays(10)),
            MakeInvoice(Guid.NewGuid(), supplierId, branchId, SupplierInvoiceStatus.Matched, 250m,
                DateTimeOffset.UtcNow.AddDays(5)),
            MakeInvoice(Guid.NewGuid(), supplierId, branchId, SupplierInvoiceStatus.Approved, 50m,
                DateTimeOffset.UtcNow.AddDays(-5)));
        await db.SaveChangesAsync();

        var service = BuildService(db);
        var result = await service.GetSupplierBalanceAsync(supplierId);

        Assert.Equal(supplierId, result.SupplierId);
        Assert.Equal(400m, result.OutstandingBalance);
    }

    [Fact]
    public async Task FIN_040_SupplierBalance_ExcludesPaidAndCancelled()
    {
        await using var db = NewContext();
        var supplierId = Guid.NewGuid();
        var branchId = Guid.NewGuid();

        db.SupplierInvoices.AddRange(
            MakeInvoice(Guid.NewGuid(), supplierId, branchId, SupplierInvoiceStatus.Paid, 500m,
                DateTimeOffset.UtcNow.AddDays(-10)),
            MakeInvoice(Guid.NewGuid(), supplierId, branchId, SupplierInvoiceStatus.Cancelled, 300m,
                DateTimeOffset.UtcNow.AddDays(-10)),
            MakeInvoice(Guid.NewGuid(), supplierId, branchId, SupplierInvoiceStatus.Draft, 100m,
                DateTimeOffset.UtcNow.AddDays(10)));
        await db.SaveChangesAsync();

        var service = BuildService(db);
        var result = await service.GetSupplierBalanceAsync(supplierId);

        Assert.Equal(100m, result.OutstandingBalance);
    }

    [Fact]
    public async Task FIN_040_SupplierBalance_NoInvoices_ReturnsZero()
    {
        await using var db = NewContext();
        var service = BuildService(db);

        var result = await service.GetSupplierBalanceAsync(Guid.NewGuid());

        Assert.Equal(0m, result.OutstandingBalance);
        Assert.Equal(0m, result.Current);
        Assert.Equal(0m, result.Age1To30);
        Assert.Equal(0m, result.Age31To60);
        Assert.Equal(0m, result.Age61To90);
        Assert.Equal(0m, result.Age90Plus);
    }

    #endregion

    #region FIN-040: Aging buckets

    [Fact]
    public async Task FIN_040_SupplierBalance_Aging_Current_WhenNotYetDue()
    {
        await using var db = NewContext();
        var supplierId = Guid.NewGuid();
        var branchId = Guid.NewGuid();

        db.SupplierInvoices.Add(MakeInvoice(
            Guid.NewGuid(), supplierId, branchId, SupplierInvoiceStatus.Draft, 100m,
            DateTimeOffset.UtcNow.AddDays(30))); // due in 30 days → current
        await db.SaveChangesAsync();

        var service = BuildService(db);
        var result = await service.GetSupplierBalanceAsync(supplierId);

        Assert.Equal(100m, result.Current);
        Assert.Equal(0m, result.Age1To30);
        Assert.Equal(0m, result.Age31To60);
        Assert.Equal(0m, result.Age61To90);
        Assert.Equal(0m, result.Age90Plus);
    }

    [Fact]
    public async Task FIN_040_SupplierBalance_Aging_1To30DaysOverdue()
    {
        await using var db = NewContext();
        var supplierId = Guid.NewGuid();
        var branchId = Guid.NewGuid();

        db.SupplierInvoices.Add(MakeInvoice(
            Guid.NewGuid(), supplierId, branchId, SupplierInvoiceStatus.Draft, 100m,
            DateTimeOffset.UtcNow.AddDays(-15))); // 15 days overdue
        await db.SaveChangesAsync();

        var service = BuildService(db);
        var result = await service.GetSupplierBalanceAsync(supplierId);

        Assert.Equal(0m, result.Current);
        Assert.Equal(100m, result.Age1To30);
        Assert.Equal(0m, result.Age31To60);
        Assert.Equal(0m, result.Age61To90);
        Assert.Equal(0m, result.Age90Plus);
    }

    [Fact]
    public async Task FIN_040_SupplierBalance_Aging_31To60DaysOverdue()
    {
        await using var db = NewContext();
        var supplierId = Guid.NewGuid();
        var branchId = Guid.NewGuid();

        db.SupplierInvoices.Add(MakeInvoice(
            Guid.NewGuid(), supplierId, branchId, SupplierInvoiceStatus.Draft, 100m,
            DateTimeOffset.UtcNow.AddDays(-45))); // 45 days overdue
        await db.SaveChangesAsync();

        var service = BuildService(db);
        var result = await service.GetSupplierBalanceAsync(supplierId);

        Assert.Equal(0m, result.Current);
        Assert.Equal(0m, result.Age1To30);
        Assert.Equal(100m, result.Age31To60);
        Assert.Equal(0m, result.Age61To90);
        Assert.Equal(0m, result.Age90Plus);
    }

    [Fact]
    public async Task FIN_040_SupplierBalance_Aging_61To90DaysOverdue()
    {
        await using var db = NewContext();
        var supplierId = Guid.NewGuid();
        var branchId = Guid.NewGuid();

        db.SupplierInvoices.Add(MakeInvoice(
            Guid.NewGuid(), supplierId, branchId, SupplierInvoiceStatus.Draft, 100m,
            DateTimeOffset.UtcNow.AddDays(-75))); // 75 days overdue
        await db.SaveChangesAsync();

        var service = BuildService(db);
        var result = await service.GetSupplierBalanceAsync(supplierId);

        Assert.Equal(0m, result.Current);
        Assert.Equal(0m, result.Age1To30);
        Assert.Equal(0m, result.Age31To60);
        Assert.Equal(100m, result.Age61To90);
        Assert.Equal(0m, result.Age90Plus);
    }

    [Fact]
    public async Task FIN_040_SupplierBalance_Aging_90PlusDaysOverdue()
    {
        await using var db = NewContext();
        var supplierId = Guid.NewGuid();
        var branchId = Guid.NewGuid();

        db.SupplierInvoices.Add(MakeInvoice(
            Guid.NewGuid(), supplierId, branchId, SupplierInvoiceStatus.Draft, 100m,
            DateTimeOffset.UtcNow.AddDays(-120))); // 120 days overdue
        await db.SaveChangesAsync();

        var service = BuildService(db);
        var result = await service.GetSupplierBalanceAsync(supplierId);

        Assert.Equal(0m, result.Current);
        Assert.Equal(0m, result.Age1To30);
        Assert.Equal(0m, result.Age31To60);
        Assert.Equal(0m, result.Age61To90);
        Assert.Equal(100m, result.Age90Plus);
    }

    [Fact]
    public async Task FIN_040_SupplierBalance_Aging_MixedBuckets()
    {
        await using var db = NewContext();
        var supplierId = Guid.NewGuid();
        var branchId = Guid.NewGuid();

        db.SupplierInvoices.AddRange(
            MakeInvoice(Guid.NewGuid(), supplierId, branchId, SupplierInvoiceStatus.Draft, 10m,
                DateTimeOffset.UtcNow.AddDays(10)),   // current
            MakeInvoice(Guid.NewGuid(), supplierId, branchId, SupplierInvoiceStatus.Draft, 20m,
                DateTimeOffset.UtcNow.AddDays(-10)),  // 1-30
            MakeInvoice(Guid.NewGuid(), supplierId, branchId, SupplierInvoiceStatus.Draft, 30m,
                DateTimeOffset.UtcNow.AddDays(-40)),  // 31-60
            MakeInvoice(Guid.NewGuid(), supplierId, branchId, SupplierInvoiceStatus.Draft, 40m,
                DateTimeOffset.UtcNow.AddDays(-70)),  // 61-90
            MakeInvoice(Guid.NewGuid(), supplierId, branchId, SupplierInvoiceStatus.Draft, 50m,
                DateTimeOffset.UtcNow.AddDays(-100))); // 90+
        await db.SaveChangesAsync();

        var service = BuildService(db);
        var result = await service.GetSupplierBalanceAsync(supplierId);

        Assert.Equal(150m, result.OutstandingBalance);
        Assert.Equal(10m, result.Current);
        Assert.Equal(20m, result.Age1To30);
        Assert.Equal(30m, result.Age31To60);
        Assert.Equal(40m, result.Age61To90);
        Assert.Equal(50m, result.Age90Plus);
    }

    [Fact]
    public async Task FIN_040_SupplierBalance_Aging_DueDateExactlyToday_IsCurrent()
    {
        await using var db = NewContext();
        var supplierId = Guid.NewGuid();
        var branchId = Guid.NewGuid();

        db.SupplierInvoices.Add(MakeInvoice(
            Guid.NewGuid(), supplierId, branchId, SupplierInvoiceStatus.Draft, 100m,
            DateTimeOffset.UtcNow.Date)); // due today → current (0 days overdue)
        await db.SaveChangesAsync();

        var service = BuildService(db);
        var result = await service.GetSupplierBalanceAsync(supplierId);

        Assert.Equal(100m, result.Current);
        Assert.Equal(0m, result.Age1To30);
    }

    [Fact]
    public async Task FIN_040_SupplierBalance_Aging_OneDayOverdue_Is1To30()
    {
        await using var db = NewContext();
        var supplierId = Guid.NewGuid();
        var branchId = Guid.NewGuid();

        db.SupplierInvoices.Add(MakeInvoice(
            Guid.NewGuid(), supplierId, branchId, SupplierInvoiceStatus.Draft, 100m,
            DateTimeOffset.UtcNow.Date.AddDays(-1))); // 1 day overdue
        await db.SaveChangesAsync();

        var service = BuildService(db);
        var result = await service.GetSupplierBalanceAsync(supplierId);

        Assert.Equal(0m, result.Current);
        Assert.Equal(100m, result.Age1To30);
    }

    #endregion

    #region FIN-040: GetAllSupplierBalances

    [Fact]
    public async Task FIN_040_SupplierBalance_GetAll_GroupsBySupplier()
    {
        await using var db = NewContext();
        var supplier1 = Guid.NewGuid();
        var supplier2 = Guid.NewGuid();
        var branchId = Guid.NewGuid();

        db.SupplierInvoices.AddRange(
            MakeInvoice(Guid.NewGuid(), supplier1, branchId, SupplierInvoiceStatus.Draft, 100m,
                DateTimeOffset.UtcNow.AddDays(10)),
            MakeInvoice(Guid.NewGuid(), supplier2, branchId, SupplierInvoiceStatus.Draft, 250m,
                DateTimeOffset.UtcNow.AddDays(10)));
        await db.SaveChangesAsync();

        var service = BuildService(db);
        var results = await service.GetAllSupplierBalancesAsync();

        Assert.Equal(2, results.Count);
        Assert.Single(results, r => r.SupplierId == supplier1 && r.OutstandingBalance == 100m);
        Assert.Single(results, r => r.SupplierId == supplier2 && r.OutstandingBalance == 250m);
    }

    #endregion

    #region FIN-040: As-of date

    [Fact]
    public async Task FIN_040_SupplierBalance_AsOfDate_AffectsAging()
    {
        await using var db = NewContext();
        var supplierId = Guid.NewGuid();
        var branchId = Guid.NewGuid();

        // Invoice due 20 days ago
        db.SupplierInvoices.Add(MakeInvoice(
            Guid.NewGuid(), supplierId, branchId, SupplierInvoiceStatus.Draft, 100m,
            DateTimeOffset.UtcNow.AddDays(-20)));
        await db.SaveChangesAsync();

        var service = BuildService(db);

        // As-of = now → 20 days overdue → 1-30 bucket
        var nowResult = await service.GetSupplierBalanceAsync(supplierId, DateTimeOffset.UtcNow);
        Assert.Equal(100m, nowResult.Age1To30);

        // As-of = 10 days ago → 10 days overdue → 1-30 bucket (still)
        var tenDaysAgoResult = await service.GetSupplierBalanceAsync(
            supplierId, DateTimeOffset.UtcNow.AddDays(-10));
        Assert.Equal(100m, tenDaysAgoResult.Age1To30);

        // As-of = due date → current
        var dueDateResult = await service.GetSupplierBalanceAsync(
            supplierId, DateTimeOffset.UtcNow.AddDays(-20));
        Assert.Equal(100m, dueDateResult.Current);
    }

    #endregion
}
