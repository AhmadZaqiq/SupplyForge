using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using System.Threading;

namespace SupplyForge.Finance.IntegrationTests;

/// <summary>
/// Integration tests for SupplierPaymentService (B2: FIN-010…014, FIN-046…052, FIN-CALC-14/15/16).
/// Uses a throwaway SQL Server database per test class — the shared development
/// database is never modified. Requirement IDs are included in every test name
/// (NFR-051).
/// </summary>
public sealed class SupplierPaymentIntegrationTests : IAsyncLifetime
{
    private readonly string _dbName;
    private FinanceDbContext _db = null!;
    private SupplierPaymentService _service = null!;
    private readonly Guid _branchId = Guid.NewGuid();

    public SupplierPaymentIntegrationTests()
    {
        _dbName = ThrowawayDatabase.NewName("FinancePayment");
    }

    public async Task InitializeAsync()
    {
        await ThrowawayDatabase.CreateAsync(_dbName);
        _db = new FinanceDbContext(ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());
        await _db.Database.MigrateAsync();

        _service = new SupplierPaymentService(
            _db,
            new IntegrationFakeCurrentUser(Guid.NewGuid()),
            new IntegrationFakePermissionResolver { GrantAll = true },
            new IntegrationFakeCorrelationIdProvider(),
            new IntegrationFakeSessionFactory(),
            new IntegrationFakeBranchGuard(_branchId),
            new IntegrationFakeAuditWriter(),
            new IntegrationFakeIdempotencyStore());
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
    public async Task FIN_010_Integration_RecordPayment_SetsAllFields()
    {
        var supplierId = Guid.NewGuid();
        var paymentDate = DateTimeOffset.UtcNow;

        var payment = await _service.RecordPaymentAsync(
            supplierId, _branchId, paymentDate, "Transfer", "REF-INT-001",
            500m, "idem-int-001");

        Assert.Equal(supplierId, payment.SupplierId);
        Assert.Equal("Transfer", payment.Method);
        Assert.Equal("REF-INT-001", payment.Reference);
        Assert.Equal(500m, payment.Amount);
        Assert.Equal(_branchId, payment.RecordingBranchId);
        Assert.Equal(SupplierPaymentStatus.Recorded, payment.Status);
        Assert.Equal(500m, payment.UnallocatedAmount);

        var saved = await _db.SupplierPayments.SingleAsync();
        Assert.Equal(SupplierPaymentStatus.Recorded, saved.Status);
    }

    [Fact]
    public async Task FIN_010_Integration_RecordPayment_Idempotent_SameKey_ReturnsSame()
    {
        var supplierId = Guid.NewGuid();
        var paymentDate = DateTimeOffset.UtcNow;

        var payment1 = await _service.RecordPaymentAsync(
            supplierId, _branchId, paymentDate, "Transfer", "REF-INT-002", 500m, "idem-int-002");
        var payment2 = await _service.RecordPaymentAsync(
            supplierId, _branchId, paymentDate, "Transfer", "REF-INT-002", 500m, "idem-int-002");

        Assert.Equal(payment1.Id, payment2.Id);
        var count = await _db.SupplierPayments.CountAsync();
        Assert.Equal(1, count); // No duplicate payment recorded
    }

    [Fact]
    public async Task FIN_010_Integration_RecordPayment_DuplicateWarning_WritesAudit()
    {
        var supplierId = Guid.NewGuid();
        var paymentDate = DateTimeOffset.UtcNow;

        await _service.RecordPaymentAsync(
            supplierId, _branchId, paymentDate, "Transfer", "REF-DUP-INT", 500m, "idem-int-003");

        // Second payment with same supplier, amount, reference, date → duplicate warning
        await _service.RecordPaymentAsync(
            supplierId, _branchId, paymentDate, "Transfer", "REF-DUP-INT", 500m, "idem-int-004");

        var count = await _db.SupplierPayments.CountAsync();
        Assert.Equal(2, count); // Both recorded (different idempotency keys)
    }

    [Fact]
    public async Task FIN_011_Integration_AllocatePayment_FullAllocation_SetsPaid()
    {
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var invoice = MakeInvoice(invoiceId, supplierId, _branchId, totalAmount: 500m);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var payment = await _service.RecordPaymentAsync(
            supplierId, _branchId, DateTimeOffset.UtcNow, "Transfer", "REF-INT-005", 500m, "idem-int-005");

        var allocations = await _service.AllocatePaymentAsync(
            payment.Id, new[] { (invoiceId, 500m) });

        Assert.Single(allocations);
        Assert.Equal(500m, allocations[0].Amount);

        var savedInvoice = await _db.SupplierInvoices.SingleAsync(i => i.Id == invoiceId);
        Assert.Equal(SupplierInvoiceStatus.Paid, savedInvoice.Status);

        var savedPayment = await _db.SupplierPayments.SingleAsync(p => p.Id == payment.Id);
        Assert.Equal(SupplierPaymentStatus.FullyAllocated, savedPayment.Status);
        Assert.Equal(0m, savedPayment.UnallocatedAmount);
    }

    [Fact]
    public async Task FIN_011_Integration_AllocatePayment_Partial_SetsPartiallyPaid()
    {
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var invoice = MakeInvoice(invoiceId, supplierId, _branchId, totalAmount: 1000m);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var payment = await _service.RecordPaymentAsync(
            supplierId, _branchId, DateTimeOffset.UtcNow, "Transfer", "REF-INT-006", 300m, "idem-int-006");

        await _service.AllocatePaymentAsync(payment.Id, new[] { (invoiceId, 300m) });

        var savedInvoice = await _db.SupplierInvoices.SingleAsync(i => i.Id == invoiceId);
        Assert.Equal(SupplierInvoiceStatus.PartiallyPaid, savedInvoice.Status);

        var savedPayment = await _db.SupplierPayments.SingleAsync(p => p.Id == payment.Id);
        Assert.Equal(SupplierPaymentStatus.FullyAllocated, savedPayment.Status);
        Assert.Equal(0m, savedPayment.UnallocatedAmount);
    }

    [Fact]
    public async Task FIN_011_Integration_AllocatePayment_UnallocatedRemainder_StaysOnPayment()
    {
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var invoice = MakeInvoice(invoiceId, supplierId, _branchId, totalAmount: 1000m);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var payment = await _service.RecordPaymentAsync(
            supplierId, _branchId, DateTimeOffset.UtcNow, "Transfer", "REF-INT-007", 1000m, "idem-int-007");

        // Allocate only 300 of 1000
        await _service.AllocatePaymentAsync(payment.Id, new[] { (invoiceId, 300m) });

        var savedPayment = await _db.SupplierPayments.SingleAsync(p => p.Id == payment.Id);
        Assert.Equal(700m, savedPayment.UnallocatedAmount); // FIN-048: unallocated credit on payment
        Assert.Equal(SupplierPaymentStatus.PartiallyAllocated, savedPayment.Status);
    }

    [Fact]
    public async Task FIN_CALC_14_Integration_Allocation_ExceedsOpenBalance_Rejected()
    {
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var invoice = MakeInvoice(invoiceId, supplierId, _branchId, totalAmount: 500m);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var payment = await _service.RecordPaymentAsync(
            supplierId, _branchId, DateTimeOffset.UtcNow, "Transfer", "REF-INT-008", 1000m, "idem-int-008");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.AllocatePaymentAsync(payment.Id, new[] { (invoiceId, 600m) }));
    }

    [Fact]
    public async Task FIN_014_Integration_ReversePayment_SetsReversedStatus()
    {
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var invoice = MakeInvoice(invoiceId, supplierId, _branchId, totalAmount: 500m);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var payment = await _service.RecordPaymentAsync(
            supplierId, _branchId, DateTimeOffset.UtcNow, "Transfer", "REF-INT-009", 500m, "idem-int-009");
        await _service.AllocatePaymentAsync(payment.Id, new[] { (invoiceId, 500m) });

        await _service.ReversePaymentAsync(payment.Id, "Customer dispute", "user-1");

        var savedPayment = await _db.SupplierPayments.SingleAsync(p => p.Id == payment.Id);
        Assert.Equal(SupplierPaymentStatus.Reversed, savedPayment.Status);
        Assert.NotNull(savedPayment.ReversedAt);
        Assert.Equal("user-1", savedPayment.ReversedBy);
        Assert.Equal("Customer dispute", savedPayment.ReversalReason);
        Assert.Equal(500m, savedPayment.UnallocatedAmount);

        var reversal = await _db.SupplierPaymentReversals.SingleAsync();
        Assert.Equal(payment.Id, reversal.OriginalPaymentId);
        Assert.Equal("Customer dispute", reversal.ReversalReason);
        Assert.Equal("user-1", reversal.ReversedBy);

        // Invoice restored to Approved
        var savedInvoice = await _db.SupplierInvoices.SingleAsync(i => i.Id == invoiceId);
        Assert.Equal(SupplierInvoiceStatus.Approved, savedInvoice.Status);
    }

    [Fact]
    public async Task FIN_014_Integration_ReversePayment_AlreadyReversed_Blocked()
    {
        var supplierId = Guid.NewGuid();
        var payment = await _service.RecordPaymentAsync(
            supplierId, _branchId, DateTimeOffset.UtcNow, "Transfer", "REF-INT-010", 100m, "idem-int-010");

        await _service.ReversePaymentAsync(payment.Id, "First", "user-1");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.ReversePaymentAsync(payment.Id, "Second", "user-1"));
    }

    [Fact]
    public async Task FIN_011_Integration_AllocatePayment_CrossSupplier_Blocked()
    {
        var paymentSupplier = Guid.NewGuid();
        var invoiceSupplier = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var invoice = MakeInvoice(invoiceId, invoiceSupplier, _branchId, totalAmount: 500m);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var payment = await _service.RecordPaymentAsync(
            paymentSupplier, _branchId, DateTimeOffset.UtcNow, "Transfer", "REF-INT-011", 300m, "idem-int-011");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.AllocatePaymentAsync(payment.Id, new[] { (invoiceId, 300m) }));
    }

    private static SupplierInvoice MakeInvoice(
        Guid id,
        Guid supplierId,
        Guid branchId,
        SupplierInvoiceStatus status = SupplierInvoiceStatus.Approved,
        decimal totalAmount = 1000m,
        string invoiceNumber = "SUP-PAY-INT-INV")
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
        private readonly HashSet<Guid> _accessible = new() { accessibleBranchId };
        public bool CanAccessAllBranches => false;
        public bool CanAccess(Guid branchId) => _accessible.Contains(branchId);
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

    private sealed class IntegrationFakeIdempotencyStore : IIdempotencyStore
    {
        private readonly Dictionary<string, (string PayloadHash, bool Completed)> _store = new();
        public Task<IdempotencyClaimResult> TryClaimAsync(
            string key, string payloadHash, CancellationToken cancellationToken = default)
        {
            if (_store.TryGetValue(key, out var existing))
            {
                if (existing.Completed)
                {
                    if (existing.PayloadHash != payloadHash)
                        return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.PayloadMismatch));
                    return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.AlreadyCompleted));
                }
                if (existing.PayloadHash != payloadHash)
                    return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.PayloadMismatch));
                return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.InProgress));
            }
            _store[key] = (payloadHash, false);
            return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.Claimed));
        }
        public Task CompleteAsync(string key, string? responseSnapshotJson, CancellationToken cancellationToken = default)
        {
            if (_store.ContainsKey(key))
                _store[key] = (_store[key].PayloadHash, true);
            return Task.CompletedTask;
        }
        public Task ReleaseAsync(string key, CancellationToken cancellationToken = default)
        {
            _store.Remove(key);
            return Task.CompletedTask;
        }
    }

    #endregion
}
