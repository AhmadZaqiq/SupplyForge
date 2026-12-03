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
/// Unit tests for SupplierInvoiceStatusService (B2: FIN-004, FIN-005).
/// Uses the EF InMemory provider. Requirement IDs are included in every
/// test name (NFR-051).
/// </summary>
public sealed class SupplierInvoiceStatusServiceTests
{
    private static FinanceDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<FinanceDbContext>()
            .UseInMemoryDatabase($"finance-status-{Guid.NewGuid():N}")
            .Options;
        return new FinanceDbContext(options, SystemBranchScope.Create());
    }

    private static SupplierInvoice MakeInvoice(
        Guid id,
        Guid branchId,
        SupplierInvoiceStatus status = SupplierInvoiceStatus.Draft,
        string invoiceNumber = "SUP-STAT-001")
    {
        return new SupplierInvoice
        {
            Id = id,
            SupplierId = Guid.NewGuid(),
            InvoiceNumber = invoiceNumber,
            InvoiceDate = DateTimeOffset.UtcNow,
            DueDate = DateTimeOffset.UtcNow.AddDays(30),
            TaxAmount = 10.00m,
            TotalAmount = 100.00m,
            BranchId = branchId,
            Status = status,
            CreatedAt = DateTimeOffset.UtcNow,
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

    private static SupplierInvoiceStatusService BuildService(
        FinanceDbContext db,
        Guid branchId,
        FakePermissionResolver? permissionResolver = null,
        FakeBranchGuard? branchGuard = null,
        FakeAuditWriter? auditWriter = null)
    {
        return new SupplierInvoiceStatusService(
            db,
            new FakeCurrentUser(Guid.NewGuid()),
            permissionResolver ?? new FakePermissionResolver { GrantAll = true },
            new FakeCorrelationIdProvider(),
            new FakeSessionFactory(),
            branchGuard ?? new FakeBranchGuard(branchId),
            auditWriter ?? new FakeAuditWriter());
    }

    #region FIN-004: Valid transitions

    [Fact]
    public async Task FIN_004_Draft_To_Matched_SetsStatus()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, branchId, SupplierInvoiceStatus.Draft);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);
        var result = await service.TransitionAsync(id, SupplierInvoiceStatus.Matched);

        Assert.Equal(SupplierInvoiceStatus.Matched, result.Status);
        var saved = await db.SupplierInvoices.SingleAsync();
        Assert.Equal(SupplierInvoiceStatus.Matched, saved.Status);
    }

    [Fact]
    public async Task FIN_004_Draft_To_Mismatch_SetsStatus()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, branchId, SupplierInvoiceStatus.Draft);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);
        var result = await service.TransitionAsync(id, SupplierInvoiceStatus.Mismatch);

        Assert.Equal(SupplierInvoiceStatus.Mismatch, result.Status);
    }

    [Fact]
    public async Task FIN_004_Matched_To_Approved_WithPermission_SetsStatus()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, branchId, SupplierInvoiceStatus.Matched);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);
        var result = await service.TransitionAsync(id, SupplierInvoiceStatus.Approved);

        Assert.Equal(SupplierInvoiceStatus.Approved, result.Status);
    }

    [Fact]
    public async Task FIN_004_Matched_To_Disputed_SetsStatus()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, branchId, SupplierInvoiceStatus.Matched);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);
        var result = await service.TransitionAsync(id, SupplierInvoiceStatus.Disputed);

        Assert.Equal(SupplierInvoiceStatus.Disputed, result.Status);
    }

    [Fact]
    public async Task FIN_004_Matched_To_Cancelled_SetsStatus()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, branchId, SupplierInvoiceStatus.Matched);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);
        var result = await service.TransitionAsync(id, SupplierInvoiceStatus.Cancelled);

        Assert.Equal(SupplierInvoiceStatus.Cancelled, result.Status);
    }

    [Fact]
    public async Task FIN_004_Approved_To_PartiallyPaid_SetsStatus()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, branchId, SupplierInvoiceStatus.Approved);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);
        var result = await service.TransitionAsync(id, SupplierInvoiceStatus.PartiallyPaid);

        Assert.Equal(SupplierInvoiceStatus.PartiallyPaid, result.Status);
    }

    [Fact]
    public async Task FIN_004_Approved_To_Paid_SetsStatus()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, branchId, SupplierInvoiceStatus.Approved);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);
        var result = await service.TransitionAsync(id, SupplierInvoiceStatus.Paid);

        Assert.Equal(SupplierInvoiceStatus.Paid, result.Status);
    }

    [Fact]
    public async Task FIN_004_PartiallyPaid_To_Paid_SetsStatus()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, branchId, SupplierInvoiceStatus.PartiallyPaid);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);
        var result = await service.TransitionAsync(id, SupplierInvoiceStatus.Paid);

        Assert.Equal(SupplierInvoiceStatus.Paid, result.Status);
    }

    [Fact]
    public async Task FIN_004_Disputed_To_Matched_SetsStatus()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, branchId, SupplierInvoiceStatus.Disputed);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);
        var result = await service.TransitionAsync(id, SupplierInvoiceStatus.Matched);

        Assert.Equal(SupplierInvoiceStatus.Matched, result.Status);
    }

    [Fact]
    public async Task FIN_004_Disputed_To_Cancelled_SetsStatus()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, branchId, SupplierInvoiceStatus.Disputed);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);
        var result = await service.TransitionAsync(id, SupplierInvoiceStatus.Cancelled);

        Assert.Equal(SupplierInvoiceStatus.Cancelled, result.Status);
    }

    [Fact]
    public async Task FIN_004_Approved_To_Cancelled_SetsStatus()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, branchId, SupplierInvoiceStatus.Approved);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);
        var result = await service.TransitionAsync(id, SupplierInvoiceStatus.Cancelled);

        Assert.Equal(SupplierInvoiceStatus.Cancelled, result.Status);
    }

    #endregion

    #region FIN-005: Mismatch approval requires override + reason + permission

    [Fact]
    public async Task FIN_005_Mismatch_To_Approved_WithoutOverride_Blocked()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, branchId, SupplierInvoiceStatus.Mismatch);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.TransitionAsync(id, SupplierInvoiceStatus.Approved));
    }

    [Fact]
    public async Task FIN_005_Mismatch_To_Approved_WithOverrideButNoReason_Blocked()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, branchId, SupplierInvoiceStatus.Mismatch);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.TransitionAsync(id, SupplierInvoiceStatus.Approved, overrideMismatch: true));
    }

    [Fact]
    public async Task FIN_005_Mismatch_To_Approved_WithOverrideAndReason_SetsStatus()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, branchId, SupplierInvoiceStatus.Mismatch);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);
        var result = await service.TransitionAsync(
            id, SupplierInvoiceStatus.Approved, reason: "Price variance approved by manager", overrideMismatch: true);

        Assert.Equal(SupplierInvoiceStatus.Approved, result.Status);
    }

    #endregion

    #region FIN-004: Invalid transitions blocked

    [Fact]
    public async Task FIN_004_Draft_To_Approved_Blocked()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, branchId, SupplierInvoiceStatus.Draft);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.TransitionAsync(id, SupplierInvoiceStatus.Approved));
    }

    [Fact]
    public async Task FIN_004_Mismatch_To_Matched_Blocked()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, branchId, SupplierInvoiceStatus.Mismatch);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.TransitionAsync(id, SupplierInvoiceStatus.Matched));
    }

    [Fact]
    public async Task FIN_004_PartiallyPaid_To_Cancelled_Blocked()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, branchId, SupplierInvoiceStatus.PartiallyPaid);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.TransitionAsync(id, SupplierInvoiceStatus.Cancelled));
    }

    [Fact]
    public async Task FIN_004_Paid_To_Anything_Blocked()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, branchId, SupplierInvoiceStatus.Paid);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.TransitionAsync(id, SupplierInvoiceStatus.Cancelled));
    }

    [Fact]
    public async Task FIN_004_Cancelled_To_Anything_Blocked()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, branchId, SupplierInvoiceStatus.Cancelled);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.TransitionAsync(id, SupplierInvoiceStatus.Matched));
    }

    [Fact]
    public async Task FIN_004_InvoiceNotFound_Throws()
    {
        await using var db = NewContext();
        var service = BuildService(db, Guid.NewGuid());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.TransitionAsync(Guid.NewGuid(), SupplierInvoiceStatus.Matched));
    }

    #endregion

    #region FIN-004: Permission checks

    [Fact]
    public async Task FIN_004_Matched_To_Approved_WithoutPermission_Blocked()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, branchId, SupplierInvoiceStatus.Matched);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var permissionResolver = new FakePermissionResolver { GrantAll = false };
        var service = BuildService(db, branchId, permissionResolver: permissionResolver);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.TransitionAsync(id, SupplierInvoiceStatus.Approved));
    }

    [Fact]
    public async Task FIN_004_Approved_To_Paid_WithoutPermission_Blocked()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, branchId, SupplierInvoiceStatus.Approved);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var permissionResolver = new FakePermissionResolver { GrantAll = false };
        var service = BuildService(db, branchId, permissionResolver: permissionResolver);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.TransitionAsync(id, SupplierInvoiceStatus.Paid));
    }

    #endregion

    #region FIN-004: Branch isolation

    [Fact]
    public async Task FIN_004_AccessForeignBranch_Blocked()
    {
        await using var db = NewContext();
        var accessibleBranch = Guid.NewGuid();
        var foreignBranch = Guid.NewGuid();
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, foreignBranch, SupplierInvoiceStatus.Matched);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, accessibleBranch);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.TransitionAsync(id, SupplierInvoiceStatus.Approved));
    }

    #endregion

    #region FIN-004: Audit

    [Fact]
    public async Task FIN_004_Transition_WritesAuditEntry()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, branchId, SupplierInvoiceStatus.Draft);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var auditWriter = new FakeAuditWriter();
        var service = BuildService(db, branchId, auditWriter: auditWriter);
        await service.TransitionAsync(id, SupplierInvoiceStatus.Matched, reason: "Three-way match passed");

        Assert.Single(auditWriter.Writes);
        Assert.Contains("SupplierInvoiceStatusTransition", auditWriter.Writes[0]);
        Assert.Contains(id.ToString(), auditWriter.Writes[0]);
    }

    #endregion
}
