using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Shared.Data;

namespace SupplyForge.Finance.IntegrationTests;

/// <summary>
/// FIN-HTTP INC1: CustomerInvoiceQueryService (FIN-020/021/022, FIN-045,
/// BRN-010/012) on real SQL Server throwaway databases. Requirement IDs in
/// every test name (NFR-051).
/// </summary>
public sealed class CustomerInvoiceQueryIntegrationTests : IAsyncLifetime
{
    private readonly string _dbName;

    public CustomerInvoiceQueryIntegrationTests()
    {
        _dbName = ThrowawayDatabase.NewName("FinanceInvQ");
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
            await ThrowawayDatabase.CleanupAfterFailedInitializeAsync(_dbName);
            throw;
        }
    }

    public async Task DisposeAsync()
    {
        await ThrowawayDatabase.DropAsync(_dbName);
    }

    private FinanceDbContext NewDb() =>
        new(ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());

    private static CustomerInvoice NewInvoice(
        Guid customerId, decimal total, CustomerInvoiceStatus status, Guid branchId,
        DateTimeOffset? dueDate = null)
    {
        var now = DateTimeOffset.UtcNow;
        return new CustomerInvoice
        {
            Id = Guid.NewGuid(),
            InvoiceNumber = $"INV-{Guid.NewGuid():N}"[..20],
            DispatchId = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = branchId,
            CustomerId = customerId,
            InvoiceDate = now,
            DueDate = dueDate ?? now.AddDays(30),
            Subtotal = total,
            TotalAmount = total,
            Status = status,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    [Fact]
    public async Task FIN_020_Query_List_FiltersByCustomerAndStatus()
    {
        var branchId = Guid.NewGuid();
        var customerA = Guid.NewGuid();
        var customerB = Guid.NewGuid();

        await using (var db = NewDb())
        {
            db.CustomerInvoices.Add(NewInvoice(customerA, 100m, CustomerInvoiceStatus.Issued, branchId));
            db.CustomerInvoices.Add(NewInvoice(customerA, 50m, CustomerInvoiceStatus.Paid, branchId));
            db.CustomerInvoices.Add(NewInvoice(customerB, 70m, CustomerInvoiceStatus.Issued, branchId));
            await db.SaveChangesAsync();
        }

        await using var readDb = NewDb();
        var query = new CustomerInvoiceQueryService(readDb);

        var forA = await query.ListAsync(customerId: customerA);
        Assert.Equal(2, forA.Items.Count);
        Assert.All(forA.Items, dto => Assert.Equal(customerA, dto.CustomerId));

        var issued = await query.ListAsync(status: "Issued");
        Assert.Equal(2, issued.Items.Count);
        Assert.All(issued.Items, dto => Assert.Equal(nameof(CustomerInvoiceStatus.Issued), dto.Status));
    }

    [Fact]
    public async Task FIN_021_Query_Get_IncludesLinesAndCoverage()
    {
        var branchId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var invoice = NewInvoice(customerId, 120m, CustomerInvoiceStatus.Issued, branchId);
        invoice.Subtotal = 100m;
        invoice.TaxAmount = 20m;
        invoice.Lines.Add(new CustomerInvoiceLine
        {
            Id = Guid.NewGuid(),
            SalesOrderLineId = Guid.NewGuid(),
            ProductId = Guid.NewGuid(),
            Qty = 2m,
            UnitPrice = 50m,
            Discount = 0m,
            TaxRate = 20m,
            NetAmount = 100m,
            TaxAmount = 20m,
            TotalAmount = 120m,
        });

        await using (var db = NewDb())
        {
            db.CustomerInvoices.Add(invoice);
            await db.SaveChangesAsync();
        }

        await using var readDb = NewDb();
        var detail = await new CustomerInvoiceQueryService(readDb).GetAsync(invoice.Id);

        Assert.NotNull(detail);
        Assert.Equal("INV", detail!.Invoice.InvoiceNumber[..3]);
        Assert.Equal(120m, detail.Invoice.TotalAmount);
        Assert.Single(detail.Lines);
        Assert.Equal(120m, detail.Lines[0].LineTotal);
        Assert.Equal(0m, detail.AllocatedTotal);
        Assert.Equal(0m, detail.AppliedCreditNotesTotal);
        Assert.Equal(120m, detail.OpenBalance);
    }

    [Fact]
    public async Task FIN_022_Query_IsOverdueDerivedFromDueDate()
    {
        var branchId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var overdue = NewInvoice(
            customerId, 100m, CustomerInvoiceStatus.Issued, branchId,
            dueDate: DateTimeOffset.UtcNow.AddDays(-1));
        var current = NewInvoice(customerId, 100m, CustomerInvoiceStatus.Issued, branchId);

        await using (var db = NewDb())
        {
            db.CustomerInvoices.Add(overdue);
            db.CustomerInvoices.Add(current);
            await db.SaveChangesAsync();
        }

        await using var readDb = NewDb();
        var rows = await new CustomerInvoiceQueryService(readDb).ListAsync(customerId: customerId);

        Assert.Equal(2, rows.Items.Count);
        Assert.True(rows.Items.Single(r => r.Id == overdue.Id).IsOverdue);
        Assert.False(rows.Items.Single(r => r.Id == current.Id).IsOverdue);
    }

    [Fact]
    public async Task FIN_020_Query_ForeignBranchInvisible_BRN012()
    {
        var ownBranch = Guid.NewGuid();
        var foreignBranch = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var invoice = NewInvoice(customerId, 100m, CustomerInvoiceStatus.Issued, foreignBranch);

        await using (var db = NewDb())
        {
            db.CustomerInvoices.Add(invoice);
            await db.SaveChangesAsync();
        }

        await using var scopedDb = new FinanceDbContext(
            ThrowawayDatabase.Finance(_dbName), new TestScope(ownBranch));
        var query = new CustomerInvoiceQueryService(scopedDb);

        Assert.Null(await query.GetAsync(invoice.Id));
        Assert.Empty((await query.ListAsync(customerId: customerId)).Items);

        // The row exists company-wide; only the scope hides it.
        await using var systemDb = NewDb();
        Assert.Equal(1, await systemDb.CustomerInvoices.CountAsync());
    }

    private sealed record TestScope(Guid Branch) : ICurrentBranchScope
    {
        public IReadOnlyList<Guid> BranchIds => [Branch];
        public IReadOnlyList<Guid> GetAccessibleBranchIds() => BranchIds;
        public bool IsCompanyWide => false;
        public bool IsSystem => false;
        public bool HasNoBranchAccess => false;
        public bool CanAccess(Guid branchId) => branchId == Branch;
    }
}
