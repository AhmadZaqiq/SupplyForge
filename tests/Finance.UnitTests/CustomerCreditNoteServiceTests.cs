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
/// Unit tests for CustomerCreditNoteService (FIN-025 INC2). Requirement IDs
/// in every test name (NFR-051). InMemory provider; SQL Server concurrency
/// legs are covered in the integration suite.
/// </summary>
public sealed class CustomerCreditNoteServiceTests
{
    private static FinanceDbContext NewContext() =>
        new(new DbContextOptionsBuilder<FinanceDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options, SystemBranchScope.Create());

    private static CustomerCreditNoteService BuildService(
        FinanceDbContext db,
        Guid branchId,
        FakePermissionResolver? permissionResolver = null,
        FakeBranchGuard? branchGuard = null,
        FakeAuditWriter? auditWriter = null,
        FakeIdempotencyStore? idempotencyStore = null)
    {
        return new CustomerCreditNoteService(
            db,
            new FakeCurrentUser(Guid.NewGuid()),
            permissionResolver ?? new FakePermissionResolver(),
            new FakeCorrelationIdProvider(),
            new FakeSessionFactory(),
            branchGuard ?? new FakeBranchGuard(branchId),
            auditWriter ?? new FakeAuditWriter(),
            idempotencyStore ?? new FakeIdempotencyStore());
    }

    private static async Task<(CustomerInvoice Invoice, Guid CustomerId)> SeedInvoiceAsync(
        FinanceDbContext db, Guid branchId, decimal total, CustomerInvoiceStatus status, decimal? exposure = null)
    {
        var customerId = Guid.NewGuid();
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
            Subtotal = total,
            TotalAmount = total,
            Status = status,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        };
        db.CustomerInvoices.Add(invoice);
        if (exposure is { } amount)
        {
            db.CustomerCreditExposures.Add(new CustomerCreditExposure
            {
                Id = Guid.NewGuid(),
                CustomerId = customerId,
                OutstandingInvoices = amount,
                Version = 0,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                RowVersion = new byte[8],
            });
        }
        await db.SaveChangesAsync();
        return (invoice, customerId);
    }

    private static async Task SeedAllocationAsync(
        FinanceDbContext db, Guid invoiceId, Guid customerId, Guid branchId, decimal amount)
    {
        var payment = new CustomerPayment
        {
            Id = Guid.NewGuid(),
            CustomerId = customerId,
            PaymentDate = DateTimeOffset.UtcNow,
            Method = "Transfer",
            Reference = $"REF-{Guid.NewGuid():N}"[..16],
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
    public async Task FIN_025_Create_DraftNote_BranchDerivedFromInvoice()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var (invoice, customerId) = await SeedInvoiceAsync(
            db, branchId, 1000m, CustomerInvoiceStatus.Issued);
        var service = BuildService(db, branchId);

        var note = await service.CreateCreditNoteAsync(
            invoice.Id, "CN-1", 200m, "Damaged goods");

        Assert.Equal(CustomerCreditNoteStatus.Draft, note.Status);
        Assert.Equal(branchId, note.BranchId);
        Assert.Equal(customerId, note.CustomerId);
        Assert.Equal(invoice.Id, note.CustomerInvoiceId);
    }

    [Fact]
    public async Task FIN_025_Create_InvalidAmount_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var (invoice, _) = await SeedInvoiceAsync(db, branchId, 100m, CustomerInvoiceStatus.Issued);
        var service = BuildService(db, branchId);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.CreateCreditNoteAsync(invoice.Id, "CN-1", 0m, "r"));
    }

    [Fact]
    public async Task FIN_025_Create_MissingReason_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var (invoice, _) = await SeedInvoiceAsync(db, branchId, 100m, CustomerInvoiceStatus.Issued);
        var service = BuildService(db, branchId);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.CreateCreditNoteAsync(invoice.Id, "CN-1", 10m, ""));
    }

    [Fact]
    public async Task FIN_025_Create_MissingPermission_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var (invoice, _) = await SeedInvoiceAsync(db, branchId, 100m, CustomerInvoiceStatus.Issued);
        var permissions = new FakePermissionResolver();
        permissions.DeniedPermissions.Add(PermissionCodes.FinanceCreditNoteCreate);
        var service = BuildService(db, branchId, permissionResolver: permissions);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateCreditNoteAsync(invoice.Id, "CN-1", 10m, "r"));
        Assert.Contains(PermissionCodes.FinanceCreditNoteCreate, ex.Message);
    }

    [Fact]
    public async Task BRN_011_Create_OutOfScopeBranch_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var (invoice, _) = await SeedInvoiceAsync(db, branchId, 100m, CustomerInvoiceStatus.Issued);
        var service = BuildService(db, branchId,
            branchGuard: new FakeBranchGuard(Guid.NewGuid()));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateCreditNoteAsync(invoice.Id, "CN-1", 10m, "r"));
    }

    [Fact]
    public async Task FIN_025_Create_DuplicateNoteNumber_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var (invoice, _) = await SeedInvoiceAsync(db, branchId, 100m, CustomerInvoiceStatus.Issued);
        var service = BuildService(db, branchId);

        await service.CreateCreditNoteAsync(invoice.Id, "CN-DUP", 10m, "r");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateCreditNoteAsync(invoice.Id, "CN-DUP", 10m, "r"));
        Assert.Contains("already exists", ex.Message);
    }

    [Fact]
    public async Task FIN_025_Apply_WorkedExample_PartialPaid600Credit200_StaysPartiallyPaidExposureDecremented()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var (invoice, customerId) = await SeedInvoiceAsync(
            db, branchId, 1000m, CustomerInvoiceStatus.PartiallyPaid, exposure: 400m);
        await SeedAllocationAsync(db, invoice.Id, customerId, branchId, 600m);
        var service = BuildService(db, branchId);
        var note = await service.CreateCreditNoteAsync(invoice.Id, "CN-A", 200m, "Damaged goods");

        var applied = await service.ApplyCreditNoteAsync(note.Id);

        Assert.Equal(CustomerCreditNoteStatus.Applied, applied.Status);
        var loaded = await db.CustomerInvoices.SingleAsync(i => i.Id == invoice.Id);
        Assert.Equal(CustomerInvoiceStatus.PartiallyPaid, loaded.Status);
        Assert.Equal(200m, loaded.OpenBalance(600m, 200m));
        Assert.Equal(200m, (await db.CustomerCreditExposures
            .SingleAsync(e => e.CustomerId == customerId)).OutstandingInvoices);
    }

    [Fact]
    public async Task FIN_025_Apply_PaymentsPlusCreditsCoverTotal_StatusBecomesPaid()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var (invoice, customerId) = await SeedInvoiceAsync(
            db, branchId, 1000m, CustomerInvoiceStatus.PartiallyPaid, exposure: 400m);
        await SeedAllocationAsync(db, invoice.Id, customerId, branchId, 600m);
        var service = BuildService(db, branchId);
        var note = await service.CreateCreditNoteAsync(invoice.Id, "CN-B", 400m, "Full goodwill");

        await service.ApplyCreditNoteAsync(note.Id);

        Assert.Equal(CustomerInvoiceStatus.Paid,
            (await db.CustomerInvoices.SingleAsync(i => i.Id == invoice.Id)).Status);
        Assert.Equal(0m, (await db.CustomerCreditExposures
            .SingleAsync(e => e.CustomerId == customerId)).OutstandingInvoices);
    }

    [Fact]
    public async Task FIN_025_Apply_ExceedsOpenBalance_RejectedWhole()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var (invoice, customerId) = await SeedInvoiceAsync(
            db, branchId, 1000m, CustomerInvoiceStatus.PartiallyPaid, exposure: 400m);
        await SeedAllocationAsync(db, invoice.Id, customerId, branchId, 600m);
        var service = BuildService(db, branchId);
        var note = await service.CreateCreditNoteAsync(invoice.Id, "CN-C", 500m, "Too big");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ApplyCreditNoteAsync(note.Id));

        Assert.Contains("FIN-CALC-14", ex.Message);
        Assert.Equal(CustomerCreditNoteStatus.Draft,
            (await db.CustomerCreditNotes.SingleAsync(n => n.Id == note.Id)).Status);
        Assert.Equal(400m, (await db.CustomerCreditExposures
            .SingleAsync(e => e.CustomerId == customerId)).OutstandingInvoices);
    }

    [Fact]
    public async Task FIN_025_Apply_CumulativeExceedsInvoiceTotal_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var (invoice, customerId) = await SeedInvoiceAsync(
            db, branchId, 1000m, CustomerInvoiceStatus.Paid, exposure: 0m);
        await SeedAllocationAsync(db, invoice.Id, customerId, branchId, 1000m);
        var service = BuildService(db, branchId);
        var first = await service.CreateCreditNoteAsync(invoice.Id, "CN-D1", 700m, "r1");
        var second = await service.CreateCreditNoteAsync(invoice.Id, "CN-D2", 400m, "r2");
        await service.ApplyCreditNoteAsync(first.Id);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ApplyCreditNoteAsync(second.Id));

        Assert.Contains("FIN-CALC-13", ex.Message);
        Assert.Equal(CustomerCreditNoteStatus.Draft,
            (await db.CustomerCreditNotes.SingleAsync(n => n.Id == second.Id)).Status);
    }

    [Fact]
    public async Task FIN_025_Apply_OnPaidInvoice_BecomesCustomerCredit_ExposureUnchanged()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var (invoice, customerId) = await SeedInvoiceAsync(
            db, branchId, 1000m, CustomerInvoiceStatus.Paid, exposure: 0m);
        await SeedAllocationAsync(db, invoice.Id, customerId, branchId, 1000m);
        var service = BuildService(db, branchId);
        var note = await service.CreateCreditNoteAsync(invoice.Id, "CN-E", 200m, "Late return");

        var applied = await service.ApplyCreditNoteAsync(note.Id);

        Assert.Equal(CustomerCreditNoteStatus.Applied, applied.Status);
        Assert.Equal(CustomerInvoiceStatus.Paid,
            (await db.CustomerInvoices.SingleAsync(i => i.Id == invoice.Id)).Status);
        Assert.Equal(0m, (await db.CustomerCreditExposures
            .SingleAsync(e => e.CustomerId == customerId)).OutstandingInvoices);
    }

    [Fact]
    public async Task FIN_025_Apply_MissingPermission_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var (invoice, _) = await SeedInvoiceAsync(db, branchId, 100m, CustomerInvoiceStatus.Issued);
        var service = BuildService(db, branchId);
        var note = await service.CreateCreditNoteAsync(invoice.Id, "CN-F", 10m, "r");

        var permissions = new FakePermissionResolver();
        permissions.DeniedPermissions.Add(PermissionCodes.FinanceCreditNoteApply);
        var denied = BuildService(db, branchId, permissionResolver: permissions);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            denied.ApplyCreditNoteAsync(note.Id));
    }

    [Fact]
    public async Task BRN_011_Apply_OutOfScopeBranch_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var (invoice, _) = await SeedInvoiceAsync(db, branchId, 100m, CustomerInvoiceStatus.Issued);
        var service = BuildService(db, branchId);
        var note = await service.CreateCreditNoteAsync(invoice.Id, "CN-G", 10m, "r");

        var foreign = BuildService(db, branchId,
            branchGuard: new FakeBranchGuard(Guid.NewGuid()));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            foreign.ApplyCreditNoteAsync(note.Id));
    }

    [Fact]
    public async Task FIN_025_Void_DraftNote_Voided()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var (invoice, _) = await SeedInvoiceAsync(db, branchId, 100m, CustomerInvoiceStatus.Issued);
        var service = BuildService(db, branchId);
        var note = await service.CreateCreditNoteAsync(invoice.Id, "CN-H", 10m, "r");

        var voided = await service.VoidCreditNoteAsync(note.Id);

        Assert.Equal(CustomerCreditNoteStatus.Voided, voided.Status);
    }

    [Fact]
    public async Task FIN_025_Void_AppliedNote_RestoresBalanceAndExposure()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var (invoice, customerId) = await SeedInvoiceAsync(
            db, branchId, 1000m, CustomerInvoiceStatus.PartiallyPaid, exposure: 400m);
        await SeedAllocationAsync(db, invoice.Id, customerId, branchId, 600m);
        var service = BuildService(db, branchId);
        var note = await service.CreateCreditNoteAsync(invoice.Id, "CN-I", 200m, "r");
        await service.ApplyCreditNoteAsync(note.Id);

        await service.VoidCreditNoteAsync(note.Id);

        Assert.Equal(CustomerCreditNoteStatus.Voided,
            (await db.CustomerCreditNotes.SingleAsync(n => n.Id == note.Id)).Status);
        Assert.Equal(CustomerInvoiceStatus.PartiallyPaid,
            (await db.CustomerInvoices.SingleAsync(i => i.Id == invoice.Id)).Status);
        Assert.Equal(400m, (await db.CustomerCreditExposures
            .SingleAsync(e => e.CustomerId == customerId)).OutstandingInvoices);
    }

    [Fact]
    public async Task FIN_025_Void_WouldReopenPaidInvoice_Blocked()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var (invoice, customerId) = await SeedInvoiceAsync(
            db, branchId, 1000m, CustomerInvoiceStatus.PartiallyPaid, exposure: 400m);
        await SeedAllocationAsync(db, invoice.Id, customerId, branchId, 600m);
        var service = BuildService(db, branchId);
        var note = await service.CreateCreditNoteAsync(invoice.Id, "CN-J", 400m, "r");
        await service.ApplyCreditNoteAsync(note.Id);
        Assert.Equal(CustomerInvoiceStatus.Paid,
            (await db.CustomerInvoices.SingleAsync(i => i.Id == invoice.Id)).Status);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.VoidCreditNoteAsync(note.Id));

        Assert.Contains("reopen paid invoice", ex.Message);
        Assert.Equal(CustomerCreditNoteStatus.Applied,
            (await db.CustomerCreditNotes.SingleAsync(n => n.Id == note.Id)).Status);
    }

    [Fact]
    public async Task FIN_025_Void_AlreadyVoided_Idempotent()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var (invoice, _) = await SeedInvoiceAsync(db, branchId, 100m, CustomerInvoiceStatus.Issued);
        var service = BuildService(db, branchId);
        var note = await service.CreateCreditNoteAsync(invoice.Id, "CN-K", 10m, "r");

        await service.VoidCreditNoteAsync(note.Id);
        var again = await service.VoidCreditNoteAsync(note.Id);

        Assert.Equal(CustomerCreditNoteStatus.Voided, again.Status);
        Assert.Single(await db.CustomerCreditNotes.ToListAsync());
    }

    [Fact]
    public async Task FIN_025_Apply_SameKeyReplay_NoDoubleEffect()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var (invoice, customerId) = await SeedInvoiceAsync(
            db, branchId, 1000m, CustomerInvoiceStatus.PartiallyPaid, exposure: 400m);
        await SeedAllocationAsync(db, invoice.Id, customerId, branchId, 600m);
        var store = new FakeIdempotencyStore();
        var service = BuildService(db, branchId, idempotencyStore: store);
        var note = await service.CreateCreditNoteAsync(invoice.Id, "CN-L", 200m, "r");

        var first = await service.ApplyCreditNoteAsync(note.Id, "apply-key-1");
        var second = await service.ApplyCreditNoteAsync(note.Id, "apply-key-1");

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(200m, (await db.CustomerCreditExposures
            .SingleAsync(e => e.CustomerId == customerId)).OutstandingInvoices);
    }

    [Fact]
    public async Task FIN_025_AllocateAfterCreditNote_OpenBalanceIncludesCredits()
    {
        // FIN-CALC-14 with the FIN-025 credit term active: invoice 1000,
        // applied credit 200 → open balance 800. Allocating 600 leaves
        // PartiallyPaid; allocating a further 300 (open 200) is rejected.
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var (invoice, customerId) = await SeedInvoiceAsync(
            db, branchId, 1000m, CustomerInvoiceStatus.Issued, exposure: 1000m);
        var creditService = BuildService(db, branchId);
        var note = await creditService.CreateCreditNoteAsync(invoice.Id, "CN-M", 200m, "r");
        await creditService.ApplyCreditNoteAsync(note.Id);

        var paymentService = new CustomerPaymentService(
            db,
            new FakeCurrentUser(Guid.NewGuid()),
            new FakePermissionResolver(),
            new FakeCorrelationIdProvider(),
            new FakeSessionFactory(),
            new FakeBranchGuard(branchId),
            new FakeAuditWriter(),
            new FakeIdempotencyStore());
        var payment = await paymentService.RecordPaymentAsync(
            customerId, branchId, DateTimeOffset.UtcNow, "Transfer", "REF-M1", 1000m, "pay-m1");

        await paymentService.AllocateAsync(payment.Id, [(invoice.Id, 600m)]);
        Assert.Equal(CustomerInvoiceStatus.PartiallyPaid,
            (await db.CustomerInvoices.SingleAsync(i => i.Id == invoice.Id)).Status);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            paymentService.AllocateAsync(payment.Id, [(invoice.Id, 300m)]));
        Assert.Contains("FIN-CALC-14", ex.Message);
        Assert.Equal(400m, (await db.CustomerPayments
            .SingleAsync(p => p.Id == payment.Id)).UnallocatedAmount);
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
