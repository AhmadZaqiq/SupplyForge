using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Security;

namespace SupplyForge.Finance.IntegrationTests;

/// <summary>
/// Integration tests for the FIN-025 INC1 schema (CustomerCreditNote),
/// including the worked examples from `docs/OWNER-BRIEF-2.md` seeded as
/// rows (bill 1000 / paid 600 / credit 200; fully paid case). Throwaway
/// SQL Server database per test class — the shared development database is
/// never modified. Requirement IDs in every test name (NFR-051).
/// Enforcement behavior (caps, exposure, status flips) lands in INC2;
/// INC1 proves the schema represents the brief's scenarios safely.
/// </summary>
public sealed class CustomerCreditNoteSchemaIntegrationTests : IAsyncLifetime
{
    private readonly string _dbName;

    public CustomerCreditNoteSchemaIntegrationTests()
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
            await ThrowawayDatabase.CleanupAfterFailedInitializeAsync(_dbName);
            throw;
        }
    }

    public Task DisposeAsync() => ThrowawayDatabase.DropAsync(_dbName);

    private FinanceDbContext NewDb() =>
        new(ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());

    private static CustomerInvoice NewInvoice(Guid customerId, decimal total, CustomerInvoiceStatus status, Guid branchId) => new()
    {
        Id = Guid.NewGuid(),
        InvoiceNumber = $"INV-{Guid.NewGuid():N}"[..24],
        DispatchId = Guid.NewGuid(),
        SalesOrderId = Guid.NewGuid(),
        BranchId = branchId,
        CustomerId = customerId,
        InvoiceDate = DateTimeOffset.UtcNow,
        DueDate = DateTimeOffset.UtcNow.AddDays(30),
        Subtotal = total,
        TotalAmount = total,
        Status = status,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        RowVersion = new byte[8],
    };

    private static CustomerCreditNote NewNote(
        Guid customerId, Guid invoiceId, decimal amount, string number, Guid branchId,
        CustomerCreditNoteStatus status = CustomerCreditNoteStatus.Applied) => new()
        {
            Id = Guid.NewGuid(),
            CustomerId = customerId,
            NoteNumber = number,
            NoteDate = DateTimeOffset.UtcNow,
            Amount = amount,
            Reason = "Damaged goods",
            CustomerInvoiceId = invoiceId,
            BranchId = branchId,
            Status = status,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        };

    private static async Task SeedAllocationAsync(
        FinanceDbContext db, Guid invoiceId, Guid customerId, Guid branchId, decimal amount)
    {
        var payment = new CustomerPayment
        {
            Id = Guid.NewGuid(),
            CustomerId = customerId,
            PaymentDate = DateTimeOffset.UtcNow,
            Method = "Transfer",
            Reference = $"REF-{Guid.NewGuid():N}"[..24],
            Amount = amount,
            RecordingBranchId = branchId,
            Status = CustomerPaymentStatus.Recorded,
            IdempotencyKey = $"seed:{Guid.NewGuid():N}",
            UnallocatedAmount = 0m,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        };
        db.CustomerPayments.Add(payment);
        db.CustomerPaymentAllocations.Add(new CustomerPaymentAllocation
        {
            Id = Guid.NewGuid(),
            PaymentId = payment.Id,
            CustomerInvoiceId = invoiceId,
            RecordingBranchId = branchId,
            InvoiceBranchId = branchId,
            Amount = amount,
            AllocatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task FIN_025_Integration_WorkedExample_PartialPaid600_Credit200_OpenBalance200()
    {
        await using var db = NewDb();
        var branchId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var invoice = NewInvoice(customerId, 1000m, CustomerInvoiceStatus.PartiallyPaid, branchId);
        db.CustomerInvoices.Add(invoice);
        await db.SaveChangesAsync();
        await SeedAllocationAsync(db, invoice.Id, customerId, branchId, 600m);
        db.CustomerCreditNotes.Add(NewNote(customerId, invoice.Id, 200m, "CN-A1", branchId));
        await db.SaveChangesAsync();

        var allocated = await db.CustomerPaymentAllocations
            .Where(a => a.CustomerInvoiceId == invoice.Id)
            .SumAsync(a => a.Amount);
        var credited = await db.CustomerCreditNotes
            .Where(n => n.CustomerInvoiceId == invoice.Id && n.Status == CustomerCreditNoteStatus.Applied)
            .SumAsync(n => n.Amount);
        var loaded = await db.CustomerInvoices.SingleAsync(i => i.Id == invoice.Id);

        Assert.Equal(600m, allocated);
        Assert.Equal(200m, credited);
        Assert.Equal(200m, loaded.OpenBalance(allocated, credited));
        Assert.Equal(CustomerInvoiceStatus.PartiallyPaid,
            loaded.StatusAfterCoverage(allocated, credited));
    }

    [Fact]
    public async Task FIN_025_Integration_WorkedExample_FullyPaid_Credit200_RawBalanceNegativeStatusPaid()
    {
        await using var db = NewDb();
        var branchId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var invoice = NewInvoice(customerId, 1000m, CustomerInvoiceStatus.Paid, branchId);
        db.CustomerInvoices.Add(invoice);
        await db.SaveChangesAsync();
        await SeedAllocationAsync(db, invoice.Id, customerId, branchId, 1000m);
        db.CustomerCreditNotes.Add(NewNote(customerId, invoice.Id, 200m, "CN-B1", branchId));
        await db.SaveChangesAsync();

        var allocated = await db.CustomerPaymentAllocations
            .Where(a => a.CustomerInvoiceId == invoice.Id)
            .SumAsync(a => a.Amount);
        var credited = await db.CustomerCreditNotes
            .Where(n => n.CustomerInvoiceId == invoice.Id && n.Status == CustomerCreditNoteStatus.Applied)
            .SumAsync(n => n.Amount);
        var loaded = await db.CustomerInvoices.SingleAsync(i => i.Id == invoice.Id);

        Assert.Equal(1000m, allocated);
        Assert.Equal(200m, credited);
        Assert.Equal(-200m, loaded.OpenBalance(allocated, credited));
        Assert.Equal(CustomerInvoiceStatus.Paid,
            loaded.StatusAfterCoverage(allocated, credited));
    }

    [Fact]
    public async Task FIN_025_Integration_CreditNote_UnknownInvoice_RejectedByFk()
    {
        await using var db = NewDb();
        var branchId = Guid.NewGuid();
        db.CustomerCreditNotes.Add(NewNote(
            Guid.NewGuid(), Guid.NewGuid(), 10m, "CN-FK1", branchId));

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task FIN_025_Integration_NoteNumber_UniquePerCustomer()
    {
        await using var db = NewDb();
        var branchId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var invoice = NewInvoice(customerId, 100m, CustomerInvoiceStatus.Issued, branchId);
        db.CustomerInvoices.Add(invoice);
        await db.SaveChangesAsync();

        db.CustomerCreditNotes.Add(NewNote(customerId, invoice.Id, 10m, "CN-DUP", branchId));
        await db.SaveChangesAsync();
        db.CustomerCreditNotes.Add(NewNote(customerId, invoice.Id, 10m, "CN-DUP", branchId));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task FIN_025_Integration_InvalidStatus_RejectedByCheck()
    {
        await using var db = NewDb();
        var branchId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var invoice = NewInvoice(customerId, 100m, CustomerInvoiceStatus.Issued, branchId);
        db.CustomerInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var bad = NewNote(customerId, invoice.Id, 10m, "CN-BAD", branchId);
        bad.Status = (CustomerCreditNoteStatus)99;
        db.CustomerCreditNotes.Add(bad);

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task FIN_025_Integration_BranchGuard_RejectsWriteOutsideScope()
    {
        var inScopeBranch = Guid.NewGuid();
        var foreignBranch = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        CustomerInvoice invoice;
        await using (var seedDb = NewDb())
        {
            invoice = NewInvoice(customerId, 100m, CustomerInvoiceStatus.Issued, foreignBranch);
            seedDb.CustomerInvoices.Add(invoice);
            await seedDb.SaveChangesAsync();
        }

        // Foreign-branch note via a branch-scoped context: BRN-010 write guard rejects.
        await using (var scopedDb = new FinanceDbContext(
            ThrowawayDatabase.Finance(_dbName), new TestScope(inScopeBranch)))
        {
            scopedDb.CustomerCreditNotes.Add(
                NewNote(customerId, invoice.Id, 10m, "CN-GRD1", foreignBranch));
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => scopedDb.SaveChangesAsync());
            Assert.Contains("BRN-010", ex.Message);
            Assert.Contains("CustomerCreditNote", ex.Message);
        }

        // In-scope note succeeds under the same scoped context.
        await using (var scopedDb = new FinanceDbContext(
            ThrowawayDatabase.Finance(_dbName), new TestScope(inScopeBranch)))
        {
            scopedDb.CustomerCreditNotes.Add(
                NewNote(customerId, invoice.Id, 10m, "CN-GRD2", inScopeBranch));
            await scopedDb.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task FIN_025_Integration_BranchFilter_HidesOtherBranchNotes()
    {
        var branchId = Guid.NewGuid();
        var otherBranchId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        await using (var seedDb = NewDb())
        {
            var invoice = NewInvoice(customerId, 100m, CustomerInvoiceStatus.Issued, otherBranchId);
            seedDb.CustomerInvoices.Add(invoice);
            await seedDb.SaveChangesAsync();
            seedDb.CustomerCreditNotes.Add(
                NewNote(customerId, invoice.Id, 10m, "CN-BR1", otherBranchId));
            await seedDb.SaveChangesAsync();
        }

        await using var scopedDb = new FinanceDbContext(
            ThrowawayDatabase.Finance(_dbName),
            new TestScope(branchId));
        Assert.Equal(0, await scopedDb.CustomerCreditNotes.CountAsync());
        Assert.Equal(1, await NewDb().CustomerCreditNotes.CountAsync());
    }

    private sealed record TestScope(Guid Branch) : SupplyForge.PlatformCore.Contracts.Security.ICurrentBranchScope
    {
        public IReadOnlyList<Guid> BranchIds => [Branch];
        public IReadOnlyList<Guid> GetAccessibleBranchIds() => BranchIds;
        public bool IsCompanyWide => false;
        public bool IsSystem => false;
        public bool HasNoBranchAccess => false;
        public bool CanAccess(Guid branchId) => branchId == Branch;
    }
}
