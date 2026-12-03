using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;

namespace SupplyForge.Finance.UnitTests;

/// <summary>
/// Unit tests for CreditNoteService (B2: FIN-007, FIN-CALC-13).
/// Uses the EF InMemory provider. Requirement IDs are included in every
/// test name (NFR-051).
/// </summary>
public sealed class CreditNoteServiceTests
{
    private static FinanceDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<FinanceDbContext>()
            .UseInMemoryDatabase($"finance-creditnote-{Guid.NewGuid():N}")
            .Options;
        return new FinanceDbContext(options, SystemBranchScope.Create());
    }

    private static SupplierInvoice MakeInvoice(
        Guid id,
        Guid supplierId,
        Guid branchId,
        SupplierInvoiceStatus status = SupplierInvoiceStatus.Approved,
        decimal totalAmount = 1000m,
        string invoiceNumber = "SUP-CN-INV-001")
    {
        return new SupplierInvoice
        {
            Id = id,
            SupplierId = supplierId,
            InvoiceNumber = invoiceNumber,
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

    private sealed class FakeCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserId => userId;
        public bool IsAuthenticated => true;
    }

    private sealed class FakeCorrelationIdProvider : ICorrelationIdProvider
    {
        public string? GetCorrelationId() => null;
    }

    private sealed class FakeBranchGuard(Guid accessibleBranchId) : IBranchGuard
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

    private sealed class FakePermissionResolver : IPermissionResolver
    {
        public bool GrantAll { get; set; } = true;
        public Task<bool> HasPermissionAsync(
            Guid userId, string permissionCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(GrantAll);
    }

    private sealed class FakeSessionFactory : IDbSessionFactory
    {
        public Task<IDbSession> BeginAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IDbSession>(new FakeSession());

        private sealed class FakeSession : IDbSession
        {
            public bool IsCompleted => false;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            public Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task RollbackAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        }
    }

    private sealed class FakeAuditWriter : IAuditWriter
    {
        public List<string> Writes { get; } = new();
        public Task WriteAsync(
            string actorType, string? actorId, string action, string? entityType,
            string? entityId, string? branchId, string? detailsJson,
            CancellationToken cancellationToken = default)
        {
            Writes.Add($"{action}:{entityType}:{entityId}:{detailsJson}");
            return Task.CompletedTask;
        }
    }

    private static CreditNoteService BuildService(
        FinanceDbContext db,
        Guid branchId,
        FakePermissionResolver? permissionResolver = null,
        FakeBranchGuard? branchGuard = null,
        FakeAuditWriter? auditWriter = null)
    {
        return new CreditNoteService(
            db,
            new FakeCurrentUser(Guid.NewGuid()),
            permissionResolver ?? new FakePermissionResolver { GrantAll = true },
            new FakeCorrelationIdProvider(),
            new FakeSessionFactory(),
            branchGuard ?? new FakeBranchGuard(branchId),
            auditWriter ?? new FakeAuditWriter());
    }

    #region FIN-007: Create credit note

    [Fact]
    public async Task FIN_007_CreateCreditNote_DraftStatus()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();

        var service = BuildService(db, branchId);
        var note = await service.CreateCreditNoteAsync(
            supplierId, branchId, CreditNoteType.Credit, 250m,
            "Damaged goods return", "CN-001");

        Assert.Equal(CreditNoteStatus.Draft, note.Status);
        Assert.Equal(CreditNoteType.Credit, note.Type);
        Assert.Equal(250m, note.Amount);
        Assert.Equal(supplierId, note.SupplierId);
        Assert.Equal(branchId, note.BranchId);
        Assert.Equal("CN-001", note.NoteNumber);
        Assert.Equal("Damaged goods return", note.Reason);
    }

    [Fact]
    public async Task FIN_007_CreateDebitNote_DraftStatus()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();

        var service = BuildService(db, branchId);
        var note = await service.CreateCreditNoteAsync(
            supplierId, branchId, CreditNoteType.Debit, 100m,
            "Price undercharge", "DN-001");

        Assert.Equal(CreditNoteType.Debit, note.Type);
        Assert.Equal(100m, note.Amount);
        Assert.Equal(CreditNoteStatus.Draft, note.Status);
    }

    [Fact]
    public async Task FIN_007_CreateCreditNote_ZeroAmount_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();

        var service = BuildService(db, branchId);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.CreateCreditNoteAsync(supplierId, branchId, CreditNoteType.Credit, 0m,
                "Reason", "CN-002"));
    }

    [Fact]
    public async Task FIN_007_CreateCreditNote_NegativeAmount_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();

        var service = BuildService(db, branchId);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.CreateCreditNoteAsync(supplierId, branchId, CreditNoteType.Credit, -50m,
                "Reason", "CN-003"));
    }

    [Fact]
    public async Task FIN_007_CreateCreditNote_EmptyReason_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();

        var service = BuildService(db, branchId);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.CreateCreditNoteAsync(supplierId, branchId, CreditNoteType.Credit, 100m,
                "", "CN-004"));
    }

    [Fact]
    public async Task FIN_007_CreateCreditNote_EmptyNoteNumber_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();

        var service = BuildService(db, branchId);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.CreateCreditNoteAsync(supplierId, branchId, CreditNoteType.Credit, 100m,
                "Reason", ""));
    }

    [Fact]
    public async Task FIN_007_CreateCreditNote_WithoutPermission_Blocked()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();

        var permissionResolver = new FakePermissionResolver { GrantAll = false };
        var service = BuildService(db, branchId, permissionResolver: permissionResolver);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateCreditNoteAsync(supplierId, branchId, CreditNoteType.Credit, 100m,
                "Reason", "CN-005"));
    }

    [Fact]
    public async Task FIN_007_CreateCreditNote_ForeignBranch_Blocked()
    {
        await using var db = NewContext();
        var accessibleBranch = Guid.NewGuid();
        var foreignBranch = Guid.NewGuid();
        var supplierId = Guid.NewGuid();

        var service = BuildService(db, accessibleBranch);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateCreditNoteAsync(supplierId, foreignBranch, CreditNoteType.Credit, 100m,
                "Reason", "CN-006"));
    }

    [Fact]
    public async Task FIN_007_CreateCreditNote_WritesAuditEntry()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();

        var auditWriter = new FakeAuditWriter();
        var service = BuildService(db, branchId, auditWriter: auditWriter);
        await service.CreateCreditNoteAsync(
            supplierId, branchId, CreditNoteType.Credit, 250m,
            "Damaged goods return", "CN-007");

        Assert.Single(auditWriter.Writes);
        Assert.Contains("CreditNoteCreated", auditWriter.Writes[0]);
        Assert.Contains("CN-007", auditWriter.Writes[0]);
    }

    #endregion

    #region FIN-007: Apply credit note to invoice

    [Fact]
    public async Task FIN_007_ApplyCreditNote_ToInvoice_IssuedStatus()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var invoice = MakeInvoice(invoiceId, supplierId, branchId, totalAmount: 1000m);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);
        var note = await service.CreateCreditNoteAsync(
            supplierId, branchId, CreditNoteType.Credit, 250m, "Return", "CN-008");

        var applied = await service.ApplyToInvoiceAsync(note.Id, invoiceId);

        Assert.Equal(CreditNoteStatus.Issued, applied.Status);
        Assert.Equal(invoiceId, applied.SupplierInvoiceId);

        var savedNote = await db.CreditNotes.SingleAsync(c => c.Id == note.Id);
        Assert.Equal(CreditNoteStatus.Issued, savedNote.Status);
        Assert.Equal(invoiceId, savedNote.SupplierInvoiceId);
    }

    [Fact]
    public async Task FIN_007_ApplyCreditNote_NonExistentInvoice_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();

        var service = BuildService(db, branchId);
        var note = await service.CreateCreditNoteAsync(
            supplierId, branchId, CreditNoteType.Credit, 250m, "Return", "CN-009");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ApplyToInvoiceAsync(note.Id, Guid.NewGuid()));
    }

    [Fact]
    public async Task FIN_007_ApplyCreditNote_AlreadyIssued_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var invoice = MakeInvoice(invoiceId, supplierId, branchId, totalAmount: 1000m);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);
        var note = await service.CreateCreditNoteAsync(
            supplierId, branchId, CreditNoteType.Credit, 250m, "Return", "CN-010");
        await service.ApplyToInvoiceAsync(note.Id, invoiceId);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ApplyToInvoiceAsync(note.Id, invoiceId));
    }

    [Fact]
    public async Task FIN_007_ApplyCreditNote_BranchMismatch_Rejected()
    {
        await using var db = NewContext();
        var invoiceBranch = Guid.NewGuid();
        var noteBranch = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var invoice = MakeInvoice(invoiceId, supplierId, invoiceBranch, totalAmount: 1000m);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, noteBranch);
        var note = await service.CreateCreditNoteAsync(
            supplierId, noteBranch, CreditNoteType.Credit, 250m, "Return", "CN-011");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ApplyToInvoiceAsync(note.Id, invoiceId));
    }

    [Fact]
    public async Task FIN_007_ApplyCreditNote_WithoutPermission_Blocked()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var invoice = MakeInvoice(invoiceId, supplierId, branchId, totalAmount: 1000m);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        // Create the note with full permissions
        var createService = BuildService(db, branchId, permissionResolver: new FakePermissionResolver { GrantAll = true });
        var note = await createService.CreateCreditNoteAsync(
            supplierId, branchId, CreditNoteType.Credit, 250m, "Return", "CN-012");

        // Apply with no permissions
        var applyService = BuildService(db, branchId, permissionResolver: new FakePermissionResolver { GrantAll = false });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            applyService.ApplyToInvoiceAsync(note.Id, invoiceId));
    }

    #endregion

    #region FIN-CALC-13: Credit note cap ≤ original invoice total

    [Fact]
    public async Task FIN_CALC_13_CreditNoteCap_WithinLimit_Allowed()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var invoice = MakeInvoice(invoiceId, supplierId, branchId, totalAmount: 1000m);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);

        // First credit note: 600
        var note1 = await service.CreateCreditNoteAsync(
            supplierId, branchId, CreditNoteType.Credit, 600m, "Return 1", "CN-013a");
        await service.ApplyToInvoiceAsync(note1.Id, invoiceId);

        // Second credit note: 300 (total 900 ≤ 1000)
        var note2 = await service.CreateCreditNoteAsync(
            supplierId, branchId, CreditNoteType.Credit, 300m, "Return 2", "CN-013b");
        var applied = await service.ApplyToInvoiceAsync(note2.Id, invoiceId);

        Assert.Equal(CreditNoteStatus.Issued, applied.Status);
    }

    [Fact]
    public async Task FIN_CALC_13_CreditNoteCap_ExceedsLimit_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var invoice = MakeInvoice(invoiceId, supplierId, branchId, totalAmount: 1000m);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);

        // First credit note: 600
        var note1 = await service.CreateCreditNoteAsync(
            supplierId, branchId, CreditNoteType.Credit, 600m, "Return 1", "CN-014a");
        await service.ApplyToInvoiceAsync(note1.Id, invoiceId);

        // Second credit note: 500 (total 1100 > 1000) → rejected
        var note2 = await service.CreateCreditNoteAsync(
            supplierId, branchId, CreditNoteType.Credit, 500m, "Return 2", "CN-014b");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ApplyToInvoiceAsync(note2.Id, invoiceId));
    }

    [Fact]
    public async Task FIN_CALC_13_CreditNoteCap_ExactlyAtLimit_Allowed()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var invoice = MakeInvoice(invoiceId, supplierId, branchId, totalAmount: 1000m);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);

        var note = await service.CreateCreditNoteAsync(
            supplierId, branchId, CreditNoteType.Credit, 1000m, "Full return", "CN-015");
        var applied = await service.ApplyToInvoiceAsync(note.Id, invoiceId);

        Assert.Equal(CreditNoteStatus.Issued, applied.Status);
    }

    [Fact]
    public async Task FIN_CALC_13_DebitNote_IncreasesPayable_NotCappedByCreditTotal()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var invoice = MakeInvoice(invoiceId, supplierId, branchId, totalAmount: 1000m);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);

        // Credit note: 600 (applied)
        var creditNote = await service.CreateCreditNoteAsync(
            supplierId, branchId, CreditNoteType.Credit, 600m, "Return", "CN-016a");
        await service.ApplyToInvoiceAsync(creditNote.Id, invoiceId);

        // Debit note: 200 (net = 400 ≤ 1000)
        var debitNote = await service.CreateCreditNoteAsync(
            supplierId, branchId, CreditNoteType.Debit, 200m, "Undercharge", "CN-016b");
        var applied = await service.ApplyToInvoiceAsync(debitNote.Id, invoiceId);

        Assert.Equal(CreditNoteStatus.Issued, applied.Status);
        Assert.Equal(CreditNoteType.Debit, applied.Type);
    }

    #endregion

    #region FIN-007: Void credit note

    [Fact]
    public async Task FIN_007_VoidCreditNote_IssuedToVoided()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var invoice = MakeInvoice(invoiceId, supplierId, branchId, totalAmount: 1000m);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);
        var note = await service.CreateCreditNoteAsync(
            supplierId, branchId, CreditNoteType.Credit, 250m, "Return", "CN-017");
        await service.ApplyToInvoiceAsync(note.Id, invoiceId);

        var voided = await service.VoidCreditNoteAsync(note.Id, "Customer dispute");

        Assert.Equal(CreditNoteStatus.Voided, voided.Status);

        var savedNote = await db.CreditNotes.SingleAsync(c => c.Id == note.Id);
        Assert.Equal(CreditNoteStatus.Voided, savedNote.Status);
    }

    [Fact]
    public async Task FIN_007_VoidCreditNote_AlreadyVoided_Idempotent()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var invoice = MakeInvoice(invoiceId, supplierId, branchId, totalAmount: 1000m);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);
        var note = await service.CreateCreditNoteAsync(
            supplierId, branchId, CreditNoteType.Credit, 250m, "Return", "CN-018");
        await service.ApplyToInvoiceAsync(note.Id, invoiceId);
        await service.VoidCreditNoteAsync(note.Id, "First void");

        // Second void should be idempotent (no-op, returns the same voided note)
        var result = await service.VoidCreditNoteAsync(note.Id, "Second void");

        Assert.Equal(CreditNoteStatus.Voided, result.Status);
    }

    [Fact]
    public async Task FIN_007_VoidCreditNote_DraftStatus_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();

        var service = BuildService(db, branchId);
        var note = await service.CreateCreditNoteAsync(
            supplierId, branchId, CreditNoteType.Credit, 250m, "Return", "CN-019");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.VoidCreditNoteAsync(note.Id));
    }

    [Fact]
    public async Task FIN_007_VoidCreditNote_WithoutPermission_Blocked()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var invoice = MakeInvoice(invoiceId, supplierId, branchId, totalAmount: 1000m);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        // Create and apply the note with full permissions
        var fullService = BuildService(db, branchId, permissionResolver: new FakePermissionResolver { GrantAll = true });
        var note = await fullService.CreateCreditNoteAsync(
            supplierId, branchId, CreditNoteType.Credit, 250m, "Return", "CN-020");
        await fullService.ApplyToInvoiceAsync(note.Id, invoiceId);

        // Void with no permissions
        var voidService = BuildService(db, branchId, permissionResolver: new FakePermissionResolver { GrantAll = false });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            voidService.VoidCreditNoteAsync(note.Id));
    }

    #endregion

    #region FIN-007: Branch isolation

    [Fact]
    public async Task FIN_007_ApplyCreditNote_ForeignBranchInvoice_Blocked()
    {
        await using var db = NewContext();
        var accessibleBranch = Guid.NewGuid();
        var foreignBranch = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var invoice = MakeInvoice(invoiceId, supplierId, foreignBranch, totalAmount: 1000m);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, accessibleBranch);
        var note = await service.CreateCreditNoteAsync(
            supplierId, accessibleBranch, CreditNoteType.Credit, 250m, "Return", "CN-021");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ApplyToInvoiceAsync(note.Id, invoiceId));
    }

    #endregion

    #region FIN-007: Audit

    [Fact]
    public async Task FIN_007_ApplyCreditNote_WritesAuditEntry()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var invoice = MakeInvoice(invoiceId, supplierId, branchId, totalAmount: 1000m);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var auditWriter = new FakeAuditWriter();
        var service = BuildService(db, branchId, auditWriter: auditWriter);
        var note = await service.CreateCreditNoteAsync(
            supplierId, branchId, CreditNoteType.Credit, 250m, "Return", "CN-022");
        await service.ApplyToInvoiceAsync(note.Id, invoiceId, reason: "Goods return");

        Assert.Contains(auditWriter.Writes, w => w.Contains("CreditNoteApplied"));
        Assert.Contains(auditWriter.Writes, w => w.Contains(invoiceId.ToString()));
    }

    #endregion
}
