using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Contracts.CustomerInvoice;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Shared.Data;

namespace SupplyForge.Finance.IntegrationTests;

/// <summary>
/// NFR-023 (P1A): paginated lists, indexes for common filters. Finance
/// CustomerInvoice / CustomerCreditNote list endpoints are offset-paged
/// (1-based page, default 20, max 100, deterministic ORDER BY with Id
/// tie-breaker, pre-paging total). Requirement IDs in every test name
/// (NFR-051). Service-level on real SQL Server throwaway databases.
/// </summary>
public sealed class NFR_023_FinancePagingIntegrationTests : IAsyncLifetime
{
    private readonly string _dbName = ThrowawayDatabase.NewName("NFR023Fin");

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

    public async Task DisposeAsync() => await ThrowawayDatabase.DropAsync(_dbName);

    private FinanceDbContext NewDb() =>
        new(ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());

    private static CustomerInvoice NewInvoice(
        Guid customerId, decimal total, CustomerInvoiceStatus status, Guid branchId,
        DateTimeOffset dueDate)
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
            DueDate = dueDate,
            Subtotal = total,
            TotalAmount = total,
            Status = status,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    private static CustomerCreditNote NewNote(
        Guid customerId, Guid invoiceId, decimal amount, Guid branchId,
        DateTimeOffset noteDate)
    {
        var now = DateTimeOffset.UtcNow;
        return new CustomerCreditNote
        {
            Id = Guid.NewGuid(),
            CustomerId = customerId,
            NoteNumber = $"CN-{Guid.NewGuid():N}"[..20],
            NoteDate = noteDate,
            Amount = amount,
            Reason = "price correction",
            CustomerInvoiceId = invoiceId,
            BranchId = branchId,
            Status = CustomerCreditNoteStatus.Draft,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    [Fact]
    public async Task NFR_023_Finance_Invoice_DefaultPageSize20_And_TotalCount()
    {
        var branchId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        await using (var db = NewDb())
        {
            for (var i = 0; i < 25; i++)
            {
                db.CustomerInvoices.Add(NewInvoice(customerId, 100m, CustomerInvoiceStatus.Issued, branchId, DateTimeOffset.UtcNow.AddDays(i)));
            }
            await db.SaveChangesAsync();
        }

        await using var readDb = NewDb();
        var page = await new CustomerInvoiceQueryService(readDb).ListAsync(customerId: customerId);

        Assert.Equal(20, page.Items.Count);
        Assert.Equal(25, page.TotalCount);
        Assert.Equal(1, page.Page);
        Assert.Equal(20, page.PageSize);
    }

    [Fact]
    public async Task NFR_023_Finance_Invoice_MaxPageSize100_ReturnsHundred()
    {
        var branchId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        await using (var db = NewDb())
        {
            for (var i = 0; i < 120; i++)
            {
                db.CustomerInvoices.Add(NewInvoice(customerId, 100m, CustomerInvoiceStatus.Issued, branchId, DateTimeOffset.UtcNow.AddDays(i)));
            }
            await db.SaveChangesAsync();
        }

        await using var readDb = NewDb();
        var page = await new CustomerInvoiceQueryService(readDb).ListAsync(customerId: customerId, page: 1, pageSize: 100);

        Assert.Equal(100, page.Items.Count);
        Assert.Equal(120, page.TotalCount);
        Assert.Equal(100, page.PageSize);
    }

    [Fact]
    public async Task NFR_023_Finance_Invoice_MaxPageSize101_Rejected()
    {
        var branchId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        await using (var db = NewDb())
        {
            db.CustomerInvoices.Add(NewInvoice(customerId, 100m, CustomerInvoiceStatus.Issued, branchId, DateTimeOffset.UtcNow.AddDays(1)));
            await db.SaveChangesAsync();
        }

        await using var readDb = NewDb();
        var ex = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => new CustomerInvoiceQueryService(readDb).ListAsync(customerId: customerId, page: 1, pageSize: 101));
        Assert.Equal("pageSize", ex.ParamName);
    }

    [Fact]
    public async Task NFR_023_Finance_Invoice_StableOrderingAcrossPages_NoDuplicatesOrGaps()
    {
        var branchId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        await using (var db = NewDb())
        {
            for (var i = 0; i < 25; i++)
            {
                db.CustomerInvoices.Add(NewInvoice(customerId, 100m, CustomerInvoiceStatus.Issued, branchId, DateTimeOffset.UtcNow.AddDays(i)));
            }
            await db.SaveChangesAsync();
        }

        await using var readDb = NewDb();
        var query = new CustomerInvoiceQueryService(readDb);

        // Ground truth: one full page (max 100) in canonical order.
        var ground = await query.ListAsync(customerId: customerId, page: 1, pageSize: 100);
        var expectedIds = ground.Items.Select(r => r.Id).ToList();

        var p1 = await query.ListAsync(customerId: customerId, page: 1, pageSize: 20);
        var p2 = await query.ListAsync(customerId: customerId, page: 2, pageSize: 20);
        var concatenated = p1.Items.Select(r => r.Id).Concat(p2.Items.Select(r => r.Id)).ToList();

        Assert.Equal(20, p1.Items.Count);
        Assert.Equal(5, p2.Items.Count);
        Assert.Equal(expectedIds, concatenated); // stable order, no duplicates, no gaps
        Assert.Empty(p1.Items.Intersect(p2.Items));
    }

    [Fact]
    public async Task NFR_023_Finance_Invoice_LastPageAndEmptyPage()
    {
        var branchId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        await using (var db = NewDb())
        {
            for (var i = 0; i < 25; i++)
            {
                db.CustomerInvoices.Add(NewInvoice(customerId, 100m, CustomerInvoiceStatus.Issued, branchId, DateTimeOffset.UtcNow.AddDays(i)));
            }
            await db.SaveChangesAsync();
        }

        await using var readDb = NewDb();
        var query = new CustomerInvoiceQueryService(readDb);

        var last = await query.ListAsync(customerId: customerId, page: 2, pageSize: 20);
        Assert.Equal(5, last.Items.Count);
        Assert.Equal(25, last.TotalCount);

        var beyond = await query.ListAsync(customerId: customerId, page: 3, pageSize: 20);
        Assert.Empty(beyond.Items);
        Assert.Equal(25, beyond.TotalCount);
        Assert.Equal(3, beyond.Page);
    }

    [Fact]
    public async Task NFR_023_Finance_CreditNote_DefaultMaxAndRejected_AndStableOrder()
    {
        var branchId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        await using (var db = NewDb())
        {
            // FK_CustomerCreditNote_CustomerInvoice requires a real invoice row.
            var invoice = NewInvoice(customerId, 1000m, CustomerInvoiceStatus.Issued, branchId, DateTimeOffset.UtcNow.AddDays(100));
            db.CustomerInvoices.Add(invoice);
            await db.SaveChangesAsync();
            for (var i = 0; i < 25; i++)
            {
                db.CustomerCreditNotes.Add(NewNote(customerId, invoice.Id, 10m, branchId, DateTimeOffset.UtcNow.AddDays(i)));
            }
            await db.SaveChangesAsync();
        }

        await using var readDb = NewDb();
        var query = new CustomerCreditNoteQueryService(readDb);

        var def = await query.ListAsync(customerId: customerId);
        Assert.Equal(20, def.Items.Count);
        Assert.Equal(25, def.TotalCount);

        var p1 = await query.ListAsync(customerId: customerId, page: 1, pageSize: 20);
        var p2 = await query.ListAsync(customerId: customerId, page: 2, pageSize: 20);
        Assert.Empty(p1.Items.Intersect(p2.Items)); // stable, no overlap

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => query.ListAsync(customerId: customerId, page: 1, pageSize: 101));
    }
}