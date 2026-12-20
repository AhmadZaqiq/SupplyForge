using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using System.Threading;

namespace SupplyForge.Finance.IntegrationTests;

/// <summary>
/// Integration tests for CreditNoteService (B2: FIN-007, FIN-CALC-13).
/// Uses a throwaway SQL Server database per test class — the shared development
/// database is never modified. Requirement IDs are included in every test name
/// (NFR-051).
/// </summary>
public sealed class CreditNoteIntegrationTests : IAsyncLifetime
{
    private readonly string _dbName;
    private FinanceDbContext _db = null!;
    private CreditNoteService _service = null!;
    private readonly Guid _branchId = Guid.NewGuid();

    public CreditNoteIntegrationTests()
    {
        _dbName = ThrowawayDatabase.NewName("FinanceCreditNote");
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

        _service = new CreditNoteService(
            _db,
            new IntegrationFakeCurrentUser(Guid.NewGuid()),
            new IntegrationFakePermissionResolver { GrantAll = true },
            new IntegrationFakeCorrelationIdProvider(),
            new IntegrationFakeSessionFactory(),
            new IntegrationFakeBranchGuard(_branchId),
            new IntegrationFakeAuditWriter());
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
    public async Task FIN_007_Integration_CreateCreditNote_DraftStatus()
    {
        var supplierId = Guid.NewGuid();
        var note = await _service.CreateCreditNoteAsync(
            supplierId, _branchId, CreditNoteType.Credit, 250m,
            "Damaged goods return", "CN-INT-001");

        Assert.Equal(CreditNoteStatus.Draft, note.Status);
        Assert.Equal(CreditNoteType.Credit, note.Type);
        Assert.Equal(250m, note.Amount);
        Assert.Equal(supplierId, note.SupplierId);
        Assert.Equal(_branchId, note.BranchId);
        Assert.Equal("CN-INT-001", note.NoteNumber);

        var saved = await _db.CreditNotes.SingleAsync();
        Assert.Equal(CreditNoteStatus.Draft, saved.Status);
    }

    [Fact]
    public async Task FIN_007_Integration_CreateDebitNote_DraftStatus()
    {
        var supplierId = Guid.NewGuid();
        var note = await _service.CreateCreditNoteAsync(
            supplierId, _branchId, CreditNoteType.Debit, 100m,
            "Price undercharge", "DN-INT-001");

        Assert.Equal(CreditNoteType.Debit, note.Type);
        Assert.Equal(100m, note.Amount);
        Assert.Equal(CreditNoteStatus.Draft, note.Status);
    }

    [Fact]
    public async Task FIN_007_Integration_ApplyCreditNote_ToInvoice_IssuedStatus()
    {
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var invoice = MakeInvoice(invoiceId, supplierId, _branchId, totalAmount: 1000m);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var note = await _service.CreateCreditNoteAsync(
            supplierId, _branchId, CreditNoteType.Credit, 250m, "Return", "CN-INT-002");

        var applied = await _service.ApplyToInvoiceAsync(note.Id, invoiceId);

        Assert.Equal(CreditNoteStatus.Issued, applied.Status);
        Assert.Equal(invoiceId, applied.SupplierInvoiceId);

        var saved = await _db.CreditNotes.SingleAsync(c => c.Id == note.Id);
        Assert.Equal(CreditNoteStatus.Issued, saved.Status);
        Assert.Equal(invoiceId, saved.SupplierInvoiceId);
    }

    [Fact]
    public async Task FIN_CALC_13_Integration_CreditNoteCap_ExceedsLimit_Rejected()
    {
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var invoice = MakeInvoice(invoiceId, supplierId, _branchId, totalAmount: 1000m);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        // First credit note: 600
        var note1 = await _service.CreateCreditNoteAsync(
            supplierId, _branchId, CreditNoteType.Credit, 600m, "Return 1", "CN-INT-003a");
        await _service.ApplyToInvoiceAsync(note1.Id, invoiceId);

        // Second credit note: 500 (total 1100 > 1000) → rejected
        var note2 = await _service.CreateCreditNoteAsync(
            supplierId, _branchId, CreditNoteType.Credit, 500m, "Return 2", "CN-INT-003b");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.ApplyToInvoiceAsync(note2.Id, invoiceId));
    }

    [Fact]
    public async Task FIN_007_Integration_VoidCreditNote_IssuedToVoided()
    {
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var invoice = MakeInvoice(invoiceId, supplierId, _branchId, totalAmount: 1000m);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var note = await _service.CreateCreditNoteAsync(
            supplierId, _branchId, CreditNoteType.Credit, 250m, "Return", "CN-INT-004");
        await _service.ApplyToInvoiceAsync(note.Id, invoiceId);

        var voided = await _service.VoidCreditNoteAsync(note.Id, "Customer dispute");

        Assert.Equal(CreditNoteStatus.Voided, voided.Status);
        var saved = await _db.CreditNotes.SingleAsync(c => c.Id == note.Id);
        Assert.Equal(CreditNoteStatus.Voided, saved.Status);
    }

    [Fact]
    public async Task FIN_007_Integration_AccessForeignBranchInvoice_Blocked()
    {
        var foreignBranch = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var invoice = MakeInvoice(invoiceId, supplierId, foreignBranch, totalAmount: 1000m);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var note = await _service.CreateCreditNoteAsync(
            supplierId, _branchId, CreditNoteType.Credit, 250m, "Return", "CN-INT-005");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.ApplyToInvoiceAsync(note.Id, invoiceId));
    }

    private static SupplierInvoice MakeInvoice(
        Guid id,
        Guid supplierId,
        Guid branchId,
        SupplierInvoiceStatus status = SupplierInvoiceStatus.Approved,
        decimal totalAmount = 1000m,
        string invoiceNumber = "SUP-CN-INT-INV")
    {
        return new SupplierInvoice
        {
            Id = id,
            SupplierId = supplierId,
            InvoiceNumber = $"{invoiceNumber}-{Guid.NewGuid():N}",
            InvoiceDate = DateTimeOffset.UtcNow.AddDays(-30),
            DueDate = DateTimeOffset.UtcNow.AddDays(30),
            TaxAmount = 100.00m,
            TotalAmount = totalAmount,
            BranchId = branchId,
            Status = status,
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-30),
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        };
    }

    #region Fakes

    private sealed class IntegrationFakeCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserId => userId;
        public bool IsAuthenticated => true;
    }

    private sealed class IntegrationFakeCorrelationIdProvider : ICorrelationIdProvider
    {
        public string? GetCorrelationId() => null;
    }

    private sealed class IntegrationFakeBranchGuard(Guid accessibleBranchId) : IBranchGuard
    {
        public bool CanAccessAllBranches => false;
        public bool CanAccess(Guid branchId) => branchId == accessibleBranchId;
        public void RequireAccess(Guid branchId)
        {
            if (!CanAccess(branchId))
                throw new InvalidOperationException($"Branch {branchId} is not accessible.");
        }
        public bool TryRequireAccess(Guid branchId) => CanAccess(branchId);
    }

    private sealed class IntegrationFakePermissionResolver : IPermissionResolver
    {
        public bool GrantAll { get; set; } = true;
        public Task<bool> HasPermissionAsync(
            Guid userId, string permissionCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(GrantAll);
    }

    private sealed class IntegrationFakeSessionFactory : IDbSessionFactory
    {
        public Task<IDbSession> BeginAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IDbSession>(new IntegrationFakeSession());

        private sealed class IntegrationFakeSession : IDbSession
        {
            public bool IsCompleted => false;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            public Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task RollbackAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        }
    }

    private sealed class IntegrationFakeAuditWriter : IAuditWriter
    {
        public Task WriteAsync(
            string actorType, string? actorId, string action, string? entityType,
            string? entityId, string? branchId, string? detailsJson,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    #endregion
}
