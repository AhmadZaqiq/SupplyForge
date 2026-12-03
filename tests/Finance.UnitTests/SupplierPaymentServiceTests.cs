using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;

namespace SupplyForge.Finance.UnitTests;

/// <summary>
/// Unit tests for SupplierPaymentService (B2: FIN-010…014, FIN-046…052, FIN-CALC-14/15/16).
/// Uses the EF InMemory provider. Requirement IDs are included in every test name (NFR-051).
/// </summary>
public sealed class SupplierPaymentServiceTests
{
    private static FinanceDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<FinanceDbContext>()
            .UseInMemoryDatabase($"finance-payment-{Guid.NewGuid():N}")
            .Options;
        return new FinanceDbContext(options, SystemBranchScope.Create());
    }

    private static SupplierInvoice MakeInvoice(
        Guid id,
        Guid supplierId,
        Guid branchId,
        SupplierInvoiceStatus status = SupplierInvoiceStatus.Approved,
        decimal totalAmount = 1000m,
        string invoiceNumber = "SUP-PAY-INV-001")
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

    private sealed class FakeBranchGuard : IBranchGuard
    {
        public bool CanAccessAllBranches => false;
        private readonly HashSet<Guid> _accessible;
        public FakeBranchGuard(Guid accessibleBranchId) => _accessible = new HashSet<Guid> { accessibleBranchId };
        public FakeBranchGuard(IEnumerable<Guid> accessibleBranchIds) => _accessible = new HashSet<Guid>(accessibleBranchIds);
        public bool CanAccess(Guid branchId) => _accessible.Contains(branchId);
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

    private sealed class FakeIdempotencyStore : IIdempotencyStore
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

    private static SupplierPaymentService BuildService(
        FinanceDbContext db,
        Guid branchId,
        FakePermissionResolver? permissionResolver = null,
        FakeBranchGuard? branchGuard = null,
        FakeAuditWriter? auditWriter = null,
        FakeIdempotencyStore? idempotencyStore = null)
    {
        return new SupplierPaymentService(
            db,
            new FakeCurrentUser(Guid.NewGuid()),
            permissionResolver ?? new FakePermissionResolver { GrantAll = true },
            new FakeCorrelationIdProvider(),
            new FakeSessionFactory(),
            branchGuard ?? new FakeBranchGuard(branchId),
            auditWriter ?? new FakeAuditWriter(),
            idempotencyStore ?? new FakeIdempotencyStore());
    }

    #region FIN-010: Record payment

    [Fact]
    public async Task FIN_010_RecordPayment_SetsAllFields()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();

        var service = BuildService(db, branchId);
        var payment = await service.RecordPaymentAsync(
            supplierId, branchId, DateTimeOffset.UtcNow, "Transfer", "REF-001",
            500m, "idem-001");

        Assert.Equal(supplierId, payment.SupplierId);
        Assert.Equal("Transfer", payment.Method);
        Assert.Equal("REF-001", payment.Reference);
        Assert.Equal(500m, payment.Amount);
        Assert.Equal(branchId, payment.RecordingBranchId);
        Assert.Equal(SupplierPaymentStatus.Recorded, payment.Status);
        Assert.Equal(500m, payment.UnallocatedAmount);
        Assert.Equal("idem-001", payment.IdempotencyKey);
    }

    [Fact]
    public async Task FIN_010_RecordPayment_ZeroAmount_Rejected()
    {
        await using var db = NewContext();
        var service = BuildService(db, Guid.NewGuid());

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.RecordPaymentAsync(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, "Transfer", "REF", 0m, "idem"));
    }

    [Fact]
    public async Task FIN_010_RecordPayment_NegativeAmount_Rejected()
    {
        await using var db = NewContext();
        var service = BuildService(db, Guid.NewGuid());

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.RecordPaymentAsync(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, "Transfer", "REF", -100m, "idem"));
    }

    [Fact]
    public async Task FIN_010_RecordPayment_WithoutPermission_Blocked()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();

        var permissionResolver = new FakePermissionResolver { GrantAll = false };
        var service = BuildService(db, branchId, permissionResolver: permissionResolver);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RecordPaymentAsync(supplierId, branchId, DateTimeOffset.UtcNow, "Transfer", "REF", 100m, "idem"));
    }

    [Fact]
    public async Task FIN_010_RecordPayment_ForeignBranch_Blocked()
    {
        await using var db = NewContext();
        var accessibleBranch = Guid.NewGuid();
        var foreignBranch = Guid.NewGuid();
        var supplierId = Guid.NewGuid();

        var service = BuildService(db, accessibleBranch);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RecordPaymentAsync(supplierId, foreignBranch, DateTimeOffset.UtcNow, "Transfer", "REF", 100m, "idem"));
    }

    [Fact]
    public async Task FIN_010_RecordPayment_Idempotent_SameKey_ReturnsSame()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();

        var service = BuildService(db, branchId);
        var payment1 = await service.RecordPaymentAsync(
            supplierId, branchId, DateTimeOffset.UtcNow, "Transfer", "REF-002", 500m, "idem-002");
        var payment2 = await service.RecordPaymentAsync(
            supplierId, branchId, DateTimeOffset.UtcNow, "Transfer", "REF-002", 500m, "idem-002");

        Assert.Equal(payment1.Id, payment2.Id);
    }

    [Fact]
    public async Task FIN_010_RecordPayment_Idempotent_PayloadMismatch_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();

        var service = BuildService(db, branchId);
        await service.RecordPaymentAsync(
            supplierId, branchId, DateTimeOffset.UtcNow, "Transfer", "REF-003", 500m, "idem-003");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RecordPaymentAsync(
                supplierId, branchId, DateTimeOffset.UtcNow, "Transfer", "REF-003", 600m, "idem-003"));
    }

    #endregion

    #region FIN-011: Allocate payment

    [Fact]
    public async Task FIN_011_AllocatePayment_FullAllocation_SetsPaid()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var invoice = MakeInvoice(invoiceId, supplierId, branchId, totalAmount: 500m);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);
        var payment = await service.RecordPaymentAsync(
            supplierId, branchId, DateTimeOffset.UtcNow, "Transfer", "REF-004", 500m, "idem-004");

        var allocations = await service.AllocatePaymentAsync(
            payment.Id, new[] { (invoiceId, 500m) });

        Assert.Single(allocations);
        Assert.Equal(500m, allocations[0].Amount);
        Assert.Equal(payment.Id, allocations[0].PaymentId);

        var savedInvoice = await db.SupplierInvoices.SingleAsync(i => i.Id == invoiceId);
        Assert.Equal(SupplierInvoiceStatus.Paid, savedInvoice.Status);

        var savedPayment = await db.SupplierPayments.SingleAsync(p => p.Id == payment.Id);
        Assert.Equal(SupplierPaymentStatus.FullyAllocated, savedPayment.Status);
        Assert.Equal(0m, savedPayment.UnallocatedAmount);
    }

    [Fact]
    public async Task FIN_011_AllocatePayment_PartialAllocation_SetsPartiallyPaid()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var invoice = MakeInvoice(invoiceId, supplierId, branchId, totalAmount: 1000m);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);
        var payment = await service.RecordPaymentAsync(
            supplierId, branchId, DateTimeOffset.UtcNow, "Transfer", "REF-005", 300m, "idem-005");

        var allocations = await service.AllocatePaymentAsync(
            payment.Id, new[] { (invoiceId, 300m) });

        Assert.Single(allocations);
        Assert.Equal(300m, allocations[0].Amount);

        var savedInvoice = await db.SupplierInvoices.SingleAsync(i => i.Id == invoiceId);
        Assert.Equal(SupplierInvoiceStatus.PartiallyPaid, savedInvoice.Status);

        // Full payment amount (300) was allocated, so payment is FullyAllocated
        var savedPayment = await db.SupplierPayments.SingleAsync(p => p.Id == payment.Id);
        Assert.Equal(SupplierPaymentStatus.FullyAllocated, savedPayment.Status);
        Assert.Equal(0m, savedPayment.UnallocatedAmount);
    }

    [Fact]
    public async Task FIN_011_AllocatePayment_MultipleInvoices()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var invoice1Id = Guid.NewGuid();
        var invoice2Id = Guid.NewGuid();

        db.SupplierInvoices.Add(MakeInvoice(invoice1Id, supplierId, branchId, totalAmount: 500m));
        db.SupplierInvoices.Add(MakeInvoice(invoice2Id, supplierId, branchId, totalAmount: 500m));
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);
        var payment = await service.RecordPaymentAsync(
            supplierId, branchId, DateTimeOffset.UtcNow, "Transfer", "REF-006", 500m, "idem-006");

        var allocations = await service.AllocatePaymentAsync(
            payment.Id, new[] { (invoice1Id, 300m), (invoice2Id, 200m) });

        Assert.Equal(2, allocations.Count);
        Assert.Contains(allocations, a => a.SupplierInvoiceId == invoice1Id && a.Amount == 300m);
        Assert.Contains(allocations, a => a.SupplierInvoiceId == invoice2Id && a.Amount == 200m);

        var savedPayment = await db.SupplierPayments.SingleAsync(p => p.Id == payment.Id);
        Assert.Equal(SupplierPaymentStatus.FullyAllocated, savedPayment.Status);
        Assert.Equal(0m, savedPayment.UnallocatedAmount);
    }

    [Fact]
    public async Task FIN_011_AllocatePayment_UnallocatedRemainder_StaysOnPayment()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var invoice = MakeInvoice(invoiceId, supplierId, branchId, totalAmount: 1000m);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);
        var payment = await service.RecordPaymentAsync(
            supplierId, branchId, DateTimeOffset.UtcNow, "Transfer", "REF-007", 1000m, "idem-007");

        // Allocate only 300 of 1000
        await service.AllocatePaymentAsync(payment.Id, new[] { (invoiceId, 300m) });

        var savedPayment = await db.SupplierPayments.SingleAsync(p => p.Id == payment.Id);
        Assert.Equal(700m, savedPayment.UnallocatedAmount); // FIN-048: unallocated credit on payment
        Assert.Equal(SupplierPaymentStatus.PartiallyAllocated, savedPayment.Status);
    }

    [Fact]
    public async Task FIN_011_AllocatePayment_ExceedsUnallocated_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var invoice = MakeInvoice(invoiceId, supplierId, branchId, totalAmount: 1000m);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);
        var payment = await service.RecordPaymentAsync(
            supplierId, branchId, DateTimeOffset.UtcNow, "Transfer", "REF-008", 500m, "idem-008");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.AllocatePaymentAsync(payment.Id, new[] { (invoiceId, 600m) }));
    }

    [Fact]
    public async Task FIN_011_AllocatePayment_ExceedsInvoiceOpenBalance_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var invoice = MakeInvoice(invoiceId, supplierId, branchId, totalAmount: 500m);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);
        var payment = await service.RecordPaymentAsync(
            supplierId, branchId, DateTimeOffset.UtcNow, "Transfer", "REF-009", 1000m, "idem-009");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.AllocatePaymentAsync(payment.Id, new[] { (invoiceId, 600m) }));
    }

    [Fact]
    public async Task FIN_011_AllocatePayment_WithoutPermission_Blocked()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var invoice = MakeInvoice(invoiceId, supplierId, branchId, totalAmount: 500m);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        // Create payment with full permissions
        var createService = BuildService(db, branchId, permissionResolver: new FakePermissionResolver { GrantAll = true });
        var payment = await createService.RecordPaymentAsync(
            supplierId, branchId, DateTimeOffset.UtcNow, "Transfer", "REF-010", 300m, "idem-010");

        // Allocate with no permissions
        var allocateService = BuildService(db, branchId, permissionResolver: new FakePermissionResolver { GrantAll = false });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            allocateService.AllocatePaymentAsync(payment.Id, new[] { (invoiceId, 300m) }));
    }

    [Fact]
    public async Task FIN_011_AllocatePayment_CrossBranch_RequiresCrossBranchPermission()
    {
        await using var db = NewContext();
        var paymentBranch = Guid.NewGuid();
        var invoiceBranch = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var invoice = MakeInvoice(invoiceId, supplierId, invoiceBranch, totalAmount: 500m);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        // Record payment with full permissions
        var fullService = BuildService(db, paymentBranch, permissionResolver: new FakePermissionResolver { GrantAll = true });
        var payment = await fullService.RecordPaymentAsync(
            supplierId, paymentBranch, DateTimeOffset.UtcNow, "Transfer", "REF-011", 300m, "idem-011");

        // Allocate with resolver that grants allocate but NOT cross_branch
        var selectiveResolver = new SelectivePermissionResolver(
            new[] { PermissionCodes.FinancePaymentAllocate });
        var service = new SupplierPaymentService(
            db,
            new FakeCurrentUser(Guid.NewGuid()),
            selectiveResolver,
            new FakeCorrelationIdProvider(),
            new FakeSessionFactory(),
            new FakeBranchGuard(new[] { paymentBranch, invoiceBranch }),
            new FakeAuditWriter(),
            new FakeIdempotencyStore());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.AllocatePaymentAsync(payment.Id, new[] { (invoiceId, 300m) }));
    }

    [Fact]
    public async Task FIN_011_AllocatePayment_CrossBranch_WithCrossBranchPermission_Allowed()
    {
        await using var db = NewContext();
        var paymentBranch = Guid.NewGuid();
        var invoiceBranch = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var invoice = MakeInvoice(invoiceId, supplierId, invoiceBranch, totalAmount: 500m);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        // Record payment with full permissions
        var fullService = BuildService(db, paymentBranch, permissionResolver: new FakePermissionResolver { GrantAll = true });
        var payment = await fullService.RecordPaymentAsync(
            supplierId, paymentBranch, DateTimeOffset.UtcNow, "Transfer", "REF-013", 300m, "idem-013");

        // Allocate with resolver that grants both allocate and cross_branch
        var selectiveResolver = new SelectivePermissionResolver(
            new[] { PermissionCodes.FinancePaymentAllocate, PermissionCodes.FinancePaymentCrossBranch });
        var service = new SupplierPaymentService(
            db,
            new FakeCurrentUser(Guid.NewGuid()),
            selectiveResolver,
            new FakeCorrelationIdProvider(),
            new FakeSessionFactory(),
            new FakeBranchGuard(new[] { paymentBranch, invoiceBranch }),
            new FakeAuditWriter(),
            new FakeIdempotencyStore());

        var allocations = await service.AllocatePaymentAsync(
            payment.Id, new[] { (invoiceId, 300m) });

        Assert.Single(allocations);
    }

    [Fact]
    public async Task FIN_011_AllocatePayment_CrossSupplier_Blocked()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var paymentSupplier = Guid.NewGuid();
        var invoiceSupplier = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var invoice = MakeInvoice(invoiceId, invoiceSupplier, branchId, totalAmount: 500m);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);
        var payment = await service.RecordPaymentAsync(
            paymentSupplier, branchId, DateTimeOffset.UtcNow, "Transfer", "REF-014", 300m, "idem-014");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.AllocatePaymentAsync(payment.Id, new[] { (invoiceId, 300m) }));
    }

    [Fact]
    public async Task FIN_011_AllocatePayment_DuplicateInvoice_Blocked()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var invoice = MakeInvoice(invoiceId, supplierId, branchId, totalAmount: 1000m);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);
        var payment = await service.RecordPaymentAsync(
            supplierId, branchId, DateTimeOffset.UtcNow, "Transfer", "REF-015", 1000m, "idem-015");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.AllocatePaymentAsync(payment.Id, new[] { (invoiceId, 300m), (invoiceId, 200m) }));
    }

    [Fact]
    public async Task FIN_011_AllocatePayment_InvoiceNotApproved_Blocked()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var invoice = MakeInvoice(invoiceId, supplierId, branchId, SupplierInvoiceStatus.Draft, 500m);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);
        var payment = await service.RecordPaymentAsync(
            supplierId, branchId, DateTimeOffset.UtcNow, "Transfer", "REF-016", 300m, "idem-016");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.AllocatePaymentAsync(payment.Id, new[] { (invoiceId, 300m) }));
    }

    #endregion

    #region FIN-014: Reverse payment

    [Fact]
    public async Task FIN_014_ReversePayment_SetsReversedStatus()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var invoice = MakeInvoice(invoiceId, supplierId, branchId, totalAmount: 500m);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);
        var payment = await service.RecordPaymentAsync(
            supplierId, branchId, DateTimeOffset.UtcNow, "Transfer", "REF-017", 500m, "idem-017");
        await service.AllocatePaymentAsync(payment.Id, new[] { (invoiceId, 500m) });

        await service.ReversePaymentAsync(payment.Id, "Customer dispute", "user-1");

        var savedPayment = await db.SupplierPayments.SingleAsync(p => p.Id == payment.Id);
        Assert.Equal(SupplierPaymentStatus.Reversed, savedPayment.Status);
        Assert.NotNull(savedPayment.ReversedAt);
        Assert.Equal("user-1", savedPayment.ReversedBy);
        Assert.Equal("Customer dispute", savedPayment.ReversalReason);
        Assert.Equal(500m, savedPayment.UnallocatedAmount);

        var reversal = await db.SupplierPaymentReversals.SingleAsync();
        Assert.Equal(payment.Id, reversal.OriginalPaymentId);
        Assert.Equal("Customer dispute", reversal.ReversalReason);
        Assert.Equal("user-1", reversal.ReversedBy);
    }

    [Fact]
    public async Task FIN_014_ReversePayment_RestoresInvoiceStatus()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var invoice = MakeInvoice(invoiceId, supplierId, branchId, totalAmount: 500m);
        db.SupplierInvoices.Add(invoice);
        await db.SaveChangesAsync();

        var service = BuildService(db, branchId);
        var payment = await service.RecordPaymentAsync(
            supplierId, branchId, DateTimeOffset.UtcNow, "Transfer", "REF-018", 500m, "idem-018");
        await service.AllocatePaymentAsync(payment.Id, new[] { (invoiceId, 500m) });

        // Invoice should be Paid
        Assert.Equal(SupplierInvoiceStatus.Paid, (await db.SupplierInvoices.SingleAsync(i => i.Id == invoiceId)).Status);

        await service.ReversePaymentAsync(payment.Id, "Error", "user-2");

        // Invoice should be restored to Approved (no remaining allocations)
        var savedInvoice = await db.SupplierInvoices.SingleAsync(i => i.Id == invoiceId);
        Assert.Equal(SupplierInvoiceStatus.Approved, savedInvoice.Status);
    }

    [Fact]
    public async Task FIN_014_ReversePayment_AlreadyReversed_Blocked()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();

        var service = BuildService(db, branchId);
        var payment = await service.RecordPaymentAsync(
            supplierId, branchId, DateTimeOffset.UtcNow, "Transfer", "REF-019", 100m, "idem-019");

        await service.ReversePaymentAsync(payment.Id, "First", "user-1");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ReversePaymentAsync(payment.Id, "Second", "user-1"));
    }

    [Fact]
    public async Task FIN_014_ReversePayment_WithoutPermission_Blocked()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();

        // Create payment with full permissions
        var createService = BuildService(db, branchId, permissionResolver: new FakePermissionResolver { GrantAll = true });
        var payment = await createService.RecordPaymentAsync(
            supplierId, branchId, DateTimeOffset.UtcNow, "Transfer", "REF-020", 100m, "idem-020");

        // Reverse with no permissions
        var reverseService = BuildService(db, branchId, permissionResolver: new FakePermissionResolver { GrantAll = false });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reverseService.ReversePaymentAsync(payment.Id, "Reason", "user"));
    }

    #endregion

    #region FIN-013: Duplicate payment warning

    [Fact]
    public async Task FIN_013_DuplicatePayment_WritesAuditWarning()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var paymentDate = DateTimeOffset.UtcNow;

        var service = BuildService(db, branchId);
        await service.RecordPaymentAsync(
            supplierId, branchId, paymentDate, "Transfer", "REF-DUP", 500m, "idem-021");

        var auditWriter = new FakeAuditWriter();
        var service2 = BuildService(db, branchId, auditWriter: auditWriter);
        await service2.RecordPaymentAsync(
            supplierId, branchId, paymentDate, "Transfer", "REF-DUP", 500m, "idem-022");

        Assert.Contains(auditWriter.Writes, w => w.Contains("PaymentDuplicateWarning"));
    }

    #endregion

    #region Selective permission resolver

    private sealed class SelectivePermissionResolver : IPermissionResolver
    {
        private readonly HashSet<string> _granted;
        public SelectivePermissionResolver(IEnumerable<string> granted) => _granted = new HashSet<string>(granted);
        public Task<bool> HasPermissionAsync(
            Guid userId, string permissionCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(_granted.Contains(permissionCode));
    }

    #endregion
}
