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
/// Unit tests for CustomerPaymentService (FIN-030, AR). Requirement IDs are in every
/// test name (NFR-051). Uses the InMemory provider; real SQL Server concurrency is
/// covered in the integration suite.
/// </summary>
public sealed class CustomerPaymentServiceTests
{
    private static FinanceDbContext NewContext() =>
        new(new DbContextOptionsBuilder<FinanceDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options, SystemBranchScope.Create());

    [Fact]
    public async Task FIN_030_RecordPayment_StoresFullAmountAsCustomerCredit()
    {
        await using var db = NewContext();
        var customerId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, branchId);

        var payment = await service.RecordPaymentAsync(
            customerId, branchId, DateTimeOffset.UtcNow, "Transfer", "REF-1", 500m, "key-1");

        Assert.Equal(500m, payment.Amount);
        Assert.Equal(500m, payment.UnallocatedAmount);
        Assert.Equal(CustomerPaymentStatus.Recorded, payment.Status);
        Assert.Equal(branchId, payment.RecordingBranchId);
    }

    [Fact]
    public async Task FIN_030_RecordPayment_InvalidAmount_Rejected()
    {
        await using var db = NewContext();
        var service = BuildService(db, Guid.NewGuid());
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.RecordPaymentAsync(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, "Cash", "R", 0m, "k"));
    }

    [Fact]
    public async Task FIN_030_RecordPayment_MissingReference_Rejected()
    {
        await using var db = NewContext();
        var service = BuildService(db, Guid.NewGuid());
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.RecordPaymentAsync(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, "Cash", "", 10m, "k"));
    }

    [Fact]
    public async Task FIN_030_RecordPayment_MissingPermission_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, branchId, permissionResolver: new FakePermissionResolver { GrantAll = false });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RecordPaymentAsync(Guid.NewGuid(), branchId, DateTimeOffset.UtcNow, "Cash", "R", 10m, "k"));
    }

    [Fact]
    public async Task BRN_010_RecordPayment_OutOfScopeBranch_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, branchId, branchGuard: new FakeBranchGuard(Guid.NewGuid()));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RecordPaymentAsync(Guid.NewGuid(), branchId, DateTimeOffset.UtcNow, "Cash", "R", 10m, "k"));
    }

    [Fact]
    public async Task FIN_013_RecordPayment_Duplicate_WritesWarning()
    {
        await using var db = NewContext();
        var customerId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var date = DateTimeOffset.UtcNow;
        var audit = new FakeAuditWriter();
        var service = BuildService(db, branchId, auditWriter: audit);

        await service.RecordPaymentAsync(customerId, branchId, date, "Cash", "DUP", 100m, "k1");
        await service.RecordPaymentAsync(customerId, branchId, date, "Cash", "DUP", 100m, "k2");

        Assert.Contains(audit.Entries, e => e.Action == "PaymentDuplicateWarning");
    }

    [Fact]
    public async Task IDEM_RecordPayment_SameKey_ReplaysOriginal_NoDouble()
    {
        await using var db = NewContext();
        var customerId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, branchId);

        var first = await service.RecordPaymentAsync(
            customerId, branchId, DateTimeOffset.UtcNow, "Cash", "R", 100m, "same-key");
        var second = await service.RecordPaymentAsync(
            customerId, branchId, DateTimeOffset.UtcNow, "Cash", "R", 100m, "same-key");

        Assert.Equal(first.Id, second.Id);
        Assert.Single(db.CustomerPayments);
    }

    [Fact]
    public async Task IDEM_RecordPayment_PayloadMismatch_Rejected()
    {
        await using var db = NewContext();
        var customerId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, branchId);

        await service.RecordPaymentAsync(customerId, branchId, DateTimeOffset.UtcNow, "Cash", "R", 100m, "pm");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RecordPaymentAsync(customerId, branchId, DateTimeOffset.UtcNow, "Cash", "R", 200m, "pm"));
    }

    [Fact]
    public async Task FIN_030_ReversePayment_CreatesReversal_NeverDeletes()
    {
        await using var db = NewContext();
        var customerId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, branchId);

        var payment = await service.RecordPaymentAsync(
            customerId, branchId, DateTimeOffset.UtcNow, "Cash", "R", 100m, "rev");
        var reversed = await service.ReversePaymentAsync(payment.Id, "customer dispute", "agent-1");

        Assert.Equal(CustomerPaymentStatus.Reversed, reversed.Status);
        Assert.Equal(0m, reversed.UnallocatedAmount);
        Assert.Single(db.CustomerPayments); // never deleted
        Assert.Single(db.CustomerPaymentReversals);
    }

    [Fact]
    public async Task FIN_030_ReversePayment_AlreadyReversed_Idempotent()
    {
        await using var db = NewContext();
        var customerId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, branchId);

        var payment = await service.RecordPaymentAsync(
            customerId, branchId, DateTimeOffset.UtcNow, "Cash", "R", 100m, "rev2");
        await service.ReversePaymentAsync(payment.Id, "r", "a");
        var again = await service.ReversePaymentAsync(payment.Id, "r", "a");

        Assert.Equal(CustomerPaymentStatus.Reversed, again.Status);
        Assert.Single(db.CustomerPaymentReversals); // no second reversal
    }

    #region FIN-030 allocation (FIN-020 INC4)

    private static async Task<(CustomerPayment Payment, CustomerInvoice Invoice)> SeedPaymentAndInvoiceAsync(
        FinanceDbContext db, Guid branchId, Guid customerId, decimal paymentAmount, decimal invoiceTotal)
    {
        var payment = new CustomerPayment
        {
            Id = Guid.NewGuid(),
            CustomerId = customerId,
            PaymentDate = DateTimeOffset.UtcNow,
            Method = "Transfer",
            Reference = "REF-ALLOC",
            Amount = paymentAmount,
            RecordingBranchId = branchId,
            Status = CustomerPaymentStatus.Recorded,
            IdempotencyKey = $"seed:{Guid.NewGuid():N}",
            UnallocatedAmount = paymentAmount,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        };
        var invoice = new CustomerInvoice
        {
            Id = Guid.NewGuid(),
            InvoiceNumber = $"INV-{Guid.NewGuid():N}"[..20],
            DispatchId = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = branchId,
            CustomerId = customerId,
            InvoiceDate = DateTimeOffset.UtcNow,
            DueDate = DateTimeOffset.UtcNow.AddDays(30),
            Subtotal = invoiceTotal,
            TaxAmount = 0m,
            ShippingAmount = 0m,
            TotalAmount = invoiceTotal,
            Status = CustomerInvoiceStatus.Issued,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        };
        db.CustomerPayments.Add(payment);
        db.CustomerInvoices.Add(invoice);
        await db.SaveChangesAsync();
        return (payment, invoice);
    }

    [Fact]
    public async Task FIN_030_Allocate_PartialPayment_PartiallyPaid()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var (payment, invoice) = await SeedPaymentAndInvoiceAsync(db, branchId, customerId, 1000m, 400m);
        var service = BuildService(db, branchId);

        var created = await service.AllocateAsync(payment.Id, [(invoice.Id, 150m)]);

        Assert.Single(created);
        Assert.Equal(150m, created[0].Amount);
        Assert.Equal(branchId, created[0].RecordingBranchId);
        Assert.Equal(branchId, created[0].InvoiceBranchId);
        Assert.Equal(850m, (await db.CustomerPayments.SingleAsync()).UnallocatedAmount);
        Assert.Equal(CustomerInvoiceStatus.PartiallyPaid,
            (await db.CustomerInvoices.SingleAsync()).Status);
    }

    [Fact]
    public async Task FIN_030_Allocate_FullPayment_Paid()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var (payment, invoice) = await SeedPaymentAndInvoiceAsync(db, branchId, customerId, 400m, 400m);
        var service = BuildService(db, branchId);

        await service.AllocateAsync(payment.Id, [(invoice.Id, 400m)]);

        Assert.Equal(0m, (await db.CustomerPayments.SingleAsync()).UnallocatedAmount);
        Assert.Equal(CustomerInvoiceStatus.Paid, (await db.CustomerInvoices.SingleAsync()).Status);
    }

    [Fact]
    public async Task FIN_030_Allocate_ExceedsOpenBalance_RejectedToUnallocated()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var (payment, invoice) = await SeedPaymentAndInvoiceAsync(db, branchId, customerId, 1000m, 400m);
        var service = BuildService(db, branchId);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.AllocateAsync(payment.Id, [(invoice.Id, 401m)]));

        Assert.Contains("FIN-CALC-14", ex.Message);
        Assert.Equal(1000m, (await db.CustomerPayments.SingleAsync()).UnallocatedAmount);
        Assert.Equal(CustomerInvoiceStatus.Issued, (await db.CustomerInvoices.SingleAsync()).Status);
        Assert.Equal(0, await db.CustomerPaymentAllocations.CountAsync());
    }

    [Fact]
    public async Task FIN_026_AllocateAcrossMultipleInvoicesSameSalesOrder()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var salesOrderId = Guid.NewGuid();
        var (payment, invoice1) = await SeedPaymentAndInvoiceAsync(db, branchId, customerId, 1000m, 300m);
        invoice1.SalesOrderId = salesOrderId;
        var invoice2 = new CustomerInvoice
        {
            Id = Guid.NewGuid(),
            InvoiceNumber = $"INV-{Guid.NewGuid():N}"[..20],
            DispatchId = Guid.NewGuid(),
            SalesOrderId = salesOrderId,
            BranchId = branchId,
            CustomerId = customerId,
            InvoiceDate = DateTimeOffset.UtcNow,
            DueDate = DateTimeOffset.UtcNow.AddDays(30),
            Subtotal = 200m,
            TotalAmount = 200m,
            Status = CustomerInvoiceStatus.Issued,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        };
        db.CustomerInvoices.Add(invoice2);
        await db.SaveChangesAsync();
        var service = BuildService(db, branchId);

        var created = await service.AllocateAsync(payment.Id, [(invoice1.Id, 300m), (invoice2.Id, 100m)]);

        Assert.Equal(2, created.Count);
        Assert.Equal(600m, (await db.CustomerPayments.SingleAsync()).UnallocatedAmount);
        Assert.Equal(CustomerInvoiceStatus.Paid,
            (await db.CustomerInvoices.SingleAsync(i => i.Id == invoice1.Id)).Status);
        Assert.Equal(CustomerInvoiceStatus.PartiallyPaid,
            (await db.CustomerInvoices.SingleAsync(i => i.Id == invoice2.Id)).Status);
    }

    [Fact]
    public async Task FIN_047_CrossBranchAllocate_WithoutPermission_Denied()
    {
        await using var db = NewContext();
        var recordingBranch = Guid.NewGuid();
        var invoiceBranch = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var (payment, invoice) = await SeedPaymentAndInvoiceAsync(db, recordingBranch, customerId, 1000m, 400m);
        invoice.BranchId = invoiceBranch;
        await db.SaveChangesAsync();

        var permissions = new FakePermissionResolver();
        permissions.DeniedPermissions.Add(PermissionCodes.FinancePaymentCrossBranch);
        var service = BuildService(db, recordingBranch,
            permissionResolver: permissions,
            branchGuard: new FakeBranchGuard(recordingBranch, invoiceBranch));

        var ex = await Assert.ThrowsAsync<BranchAccessDeniedException>(() =>
            service.AllocateAsync(payment.Id, [(invoice.Id, 100m)]));

        Assert.Contains(PermissionCodes.FinancePaymentCrossBranch, ex.Message);
        Assert.Equal(0, await db.CustomerPaymentAllocations.CountAsync());
        Assert.Equal(1000m, (await db.CustomerPayments.SingleAsync()).UnallocatedAmount);
    }

    [Fact]
    public async Task FIN_047_CrossBranchAllocate_WithPermission_Audited()
    {
        await using var db = NewContext();
        var recordingBranch = Guid.NewGuid();
        var invoiceBranch = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var (payment, invoice) = await SeedPaymentAndInvoiceAsync(db, recordingBranch, customerId, 1000m, 400m);
        invoice.BranchId = invoiceBranch;
        await db.SaveChangesAsync();

        var audit = new FakeAuditWriter();
        var service = BuildService(db, recordingBranch,
            auditWriter: audit,
            branchGuard: new FakeBranchGuard(recordingBranch, invoiceBranch));

        var created = await service.AllocateAsync(payment.Id, [(invoice.Id, 400m)]);

        var allocation = Assert.Single(created);
        Assert.Equal(recordingBranch, allocation.RecordingBranchId);
        Assert.Equal(invoiceBranch, allocation.InvoiceBranchId);
        var crossBranch = Assert.Single(audit.Entries, e => e.Action == "CustomerPaymentCrossBranchAllocated");
        Assert.Contains(recordingBranch.ToString(), crossBranch.DetailsJson);
        Assert.Contains(invoiceBranch.ToString(), crossBranch.DetailsJson);
    }

    #endregion

    private static CustomerPaymentService BuildService(
        FinanceDbContext db,
        Guid branchId,
        FakePermissionResolver? permissionResolver = null,
        FakeBranchGuard? branchGuard = null,
        FakeAuditWriter? auditWriter = null,
        FakeIdempotencyStore? idempotencyStore = null,
        Guid? userId = null)
    {
        return new CustomerPaymentService(
            db,
            new FakeCurrentUser(userId ?? Guid.NewGuid()),
            permissionResolver ?? new FakePermissionResolver { GrantAll = true },
            new FakeCorrelationIdProvider(),
            new FakeSessionFactory(),
            branchGuard ?? new FakeBranchGuard(branchId),
            auditWriter ?? new FakeAuditWriter(),
            idempotencyStore ?? new FakeIdempotencyStore());
    }

    private sealed class FakeCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserId { get; } = userId;
        public bool IsAuthenticated => true;
    }

    private sealed class FakePermissionResolver : IPermissionResolver
    {
        public bool GrantAll { get; set; } = true;
        public HashSet<string> DeniedPermissions { get; } = new();

        public Task<bool> HasPermissionAsync(
            Guid userId, string permissionCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(GrantAll && !DeniedPermissions.Contains(permissionCode));
    }

    private sealed class FakeCorrelationIdProvider : ICorrelationIdProvider
    {
        public string? GetCorrelationId() => "corr-fixed-001";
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

    private sealed class FakeBranchGuard(params Guid[] accessibleBranchIds) : IBranchGuard
    {
        private readonly HashSet<Guid> _accessible = new(accessibleBranchIds.Length > 0
            ? accessibleBranchIds
            : [Guid.Empty]);
        public bool CanAccessAllBranches => false;
        public bool CanAccess(Guid branchId) => _accessible.Contains(branchId);
        public void RequireAccess(Guid branchId)
        {
            if (!CanAccess(branchId))
                throw new InvalidOperationException($"Branch {branchId} is not accessible.");
        }
        public bool TryRequireAccess(Guid branchId) => CanAccess(branchId);
    }

    private sealed class FakeAuditWriter : IAuditWriter
    {
        public List<string> Writes { get; } = new();
        public List<AuditEntry> Entries { get; } = new();
        public Task WriteAsync(
            string actorType, string? actorId, string action, string? entityType,
            string? entityId, string? branchId, string? detailsJson,
            CancellationToken cancellationToken = default)
        {
            Writes.Add($"{action}:{entityType}:{entityId}:{detailsJson}");
            Entries.Add(new AuditEntry(actorType, actorId, action, entityType, entityId, branchId, detailsJson));
            return Task.CompletedTask;
        }
        public sealed record AuditEntry(
            string ActorType, string? ActorId, string Action, string? EntityType,
            string? EntityId, string? BranchId, string? DetailsJson);
    }

    private sealed class FakeIdempotencyStore : IIdempotencyStore
    {
        private readonly Dictionary<string, (string PayloadHash, bool Completed, string? Snapshot)> _store = new();
        public Task<IdempotencyClaimResult> TryClaimAsync(
            string key, string payloadHash, CancellationToken cancellationToken = default)
        {
            if (_store.TryGetValue(key, out var existing))
            {
                if (existing.Completed)
                {
                    if (existing.PayloadHash != payloadHash)
                        return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.PayloadMismatch));
                    return Task.FromResult(
                        new IdempotencyClaimResult(IdempotencyClaimStatus.AlreadyCompleted, existing.Snapshot));
                }
                if (existing.PayloadHash != payloadHash)
                    return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.PayloadMismatch));
                return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.InProgress));
            }
            _store[key] = (payloadHash, false, null);
            return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.Claimed));
        }
        public Task CompleteAsync(string key, string? responseSnapshotJson, CancellationToken cancellationToken = default)
        {
            if (_store.ContainsKey(key))
                _store[key] = (_store[key].PayloadHash, true, responseSnapshotJson);
            return Task.CompletedTask;
        }
        public Task ReleaseAsync(string key, CancellationToken cancellationToken = default)
        {
            _store.Remove(key);
            return Task.CompletedTask;
        }
    }
}