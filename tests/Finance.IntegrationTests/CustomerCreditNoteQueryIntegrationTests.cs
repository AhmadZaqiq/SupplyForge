using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Shared.Data;

namespace SupplyForge.Finance.IntegrationTests;

/// <summary>
/// FIN-HTTP INC3: CustomerCreditNoteQueryService (FIN-025, BRN-010/012) on
/// real SQL Server throwaway databases. Requirement IDs in every test name
/// (NFR-051).
/// </summary>
public sealed class CustomerCreditNoteQueryIntegrationTests : IAsyncLifetime
{
    private readonly string _dbName;

    public CustomerCreditNoteQueryIntegrationTests()
    {
        _dbName = ThrowawayDatabase.NewName("FinanceCnQ");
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

    private static CustomerInvoice NewInvoice(Guid customerId, Guid branchId)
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
            DueDate = now.AddDays(30),
            Subtotal = 100m,
            TotalAmount = 100m,
            Status = CustomerInvoiceStatus.Issued,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    private static CustomerCreditNote NewNote(
        Guid customerId, Guid invoiceId, decimal amount, string number,
        Guid branchId, CustomerCreditNoteStatus status = CustomerCreditNoteStatus.Draft)
    {
        var now = DateTimeOffset.UtcNow;
        return new CustomerCreditNote
        {
            Id = Guid.NewGuid(),
            CustomerId = customerId,
            NoteNumber = number,
            NoteDate = now,
            Amount = amount,
            Reason = "price correction",
            CustomerInvoiceId = invoiceId,
            BranchId = branchId,
            Status = status,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    [Fact]
    public async Task FIN_025_Query_List_FiltersByInvoiceAndStatus()
    {
        var branchId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var invoiceA = NewInvoice(customerId, branchId);
        var invoiceB = NewInvoice(customerId, branchId);

        await using (var db = NewDb())
        {
            db.CustomerInvoices.AddRange(invoiceA, invoiceB);
            db.CustomerCreditNotes.Add(NewNote(customerId, invoiceA.Id, 10m, "CN-Q1", branchId));
            db.CustomerCreditNotes.Add(NewNote(
                customerId, invoiceA.Id, 20m, "CN-Q2", branchId, CustomerCreditNoteStatus.Applied));
            db.CustomerCreditNotes.Add(NewNote(customerId, invoiceB.Id, 30m, "CN-Q3", branchId));
            await db.SaveChangesAsync();
        }

        await using var readDb = NewDb();
        var query = new CustomerCreditNoteQueryService(readDb);

        var forA = await query.ListAsync(customerInvoiceId: invoiceA.Id);
        Assert.Equal(2, forA.Items.Count);
        Assert.All(forA.Items, n => Assert.Equal(invoiceA.Id, n.CustomerInvoiceId));

        var applied = await query.ListAsync(status: "Applied");
        Assert.Single(applied.Items);
        Assert.Equal("CN-Q2", applied.Items[0].NoteNumber);
    }

    [Fact]
    public async Task FIN_025_Query_Get_ReturnsNote()
    {
        var branchId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var invoice = NewInvoice(customerId, branchId);
        var note = NewNote(customerId, invoice.Id, 15m, "CN-QG1", branchId);

        await using (var db = NewDb())
        {
            db.CustomerInvoices.Add(invoice);
            db.CustomerCreditNotes.Add(note);
            await db.SaveChangesAsync();
        }

        await using var readDb = NewDb();
        var dto = await new CustomerCreditNoteQueryService(readDb).GetAsync(note.Id);

        Assert.NotNull(dto);
        Assert.Equal(note.Id, dto!.Id);
        Assert.Equal(15m, dto.Amount);
        Assert.Equal("Draft", dto.Status);
        Assert.Equal(invoice.Id, dto.CustomerInvoiceId);
    }

    [Fact]
    public async Task FIN_025_Query_ForeignBranchInvisible_BRN012()
    {
        var ownBranch = Guid.NewGuid();
        var foreignBranch = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var invoice = NewInvoice(customerId, foreignBranch);
        var note = NewNote(customerId, invoice.Id, 10m, "CN-QB1", foreignBranch);

        await using (var db = NewDb())
        {
            db.CustomerInvoices.Add(invoice);
            db.CustomerCreditNotes.Add(note);
            await db.SaveChangesAsync();
        }

        await using var scopedDb = new FinanceDbContext(
            ThrowawayDatabase.Finance(_dbName), new TestScope(ownBranch));
        var query = new CustomerCreditNoteQueryService(scopedDb);

        Assert.Null(await query.GetAsync(note.Id));
        Assert.Empty((await query.ListAsync(customerId: customerId)).Items);

        await using var systemDb = NewDb();
        Assert.Equal(1, await systemDb.CustomerCreditNotes.CountAsync());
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
