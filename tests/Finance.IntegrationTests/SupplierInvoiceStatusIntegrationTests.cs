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
/// Integration tests for SupplierInvoiceStatusService (B2: FIN-004, FIN-005).
/// Uses a throwaway SQL Server database per test class — the shared development
/// database is never modified. Requirement IDs are included in every test name
/// (NFR-051).
/// </summary>
public sealed class SupplierInvoiceStatusIntegrationTests : IAsyncLifetime
{
    private readonly string _dbName;
    private FinanceDbContext _db = null!;
    private SupplierInvoiceStatusService _service = null!;
    private readonly Guid _branchId = Guid.NewGuid();

    public SupplierInvoiceStatusIntegrationTests()
    {
        _dbName = ThrowawayDatabase.NewName("FinanceStatus");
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

        _service = new SupplierInvoiceStatusService(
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
    public async Task FIN_004_Integration_Draft_To_Matched_SetsStatus()
    {
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, _branchId, SupplierInvoiceStatus.Draft);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var result = await _service.TransitionAsync(id, SupplierInvoiceStatus.Matched);

        Assert.Equal(SupplierInvoiceStatus.Matched, result.Status);
        var saved = await _db.SupplierInvoices.SingleAsync();
        Assert.Equal(SupplierInvoiceStatus.Matched, saved.Status);
    }

    [Fact]
    public async Task FIN_004_Integration_Draft_To_Mismatch_SetsStatus()
    {
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, _branchId, SupplierInvoiceStatus.Draft);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var result = await _service.TransitionAsync(id, SupplierInvoiceStatus.Mismatch);

        Assert.Equal(SupplierInvoiceStatus.Mismatch, result.Status);
    }

    [Fact]
    public async Task FIN_004_Integration_Matched_To_Approved_SetsStatus()
    {
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, _branchId, SupplierInvoiceStatus.Matched);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var result = await _service.TransitionAsync(id, SupplierInvoiceStatus.Approved);

        Assert.Equal(SupplierInvoiceStatus.Approved, result.Status);
    }

    [Fact]
    public async Task FIN_005_Integration_Mismatch_To_Approved_WithOverride_Reason_SetsStatus()
    {
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, _branchId, SupplierInvoiceStatus.Mismatch);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var result = await _service.TransitionAsync(
            id, SupplierInvoiceStatus.Approved,
            reason: "Price variance approved by manager",
            overrideMismatch: true);

        Assert.Equal(SupplierInvoiceStatus.Approved, result.Status);
    }

    [Fact]
    public async Task FIN_005_Integration_Mismatch_To_Approved_WithoutOverride_Blocked()
    {
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, _branchId, SupplierInvoiceStatus.Mismatch);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.TransitionAsync(id, SupplierInvoiceStatus.Approved));
    }

    [Fact]
    public async Task FIN_004_Integration_Draft_To_Approved_Blocked()
    {
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, _branchId, SupplierInvoiceStatus.Draft);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.TransitionAsync(id, SupplierInvoiceStatus.Approved));
    }

    [Fact]
    public async Task FIN_004_Integration_Paid_Terminal_Blocked()
    {
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, _branchId, SupplierInvoiceStatus.Paid);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.TransitionAsync(id, SupplierInvoiceStatus.Cancelled));
    }

    [Fact]
    public async Task FIN_004_Integration_AccessForeignBranch_Blocked()
    {
        var foreignBranch = Guid.NewGuid();
        var id = Guid.NewGuid();
        var invoice = MakeInvoice(id, foreignBranch, SupplierInvoiceStatus.Matched);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.TransitionAsync(id, SupplierInvoiceStatus.Approved));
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

    private static SupplierInvoice MakeInvoice(
        Guid id,
        Guid branchId,
        SupplierInvoiceStatus status,
        string invoiceNumber = "SUP-STAT-INT")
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
}
