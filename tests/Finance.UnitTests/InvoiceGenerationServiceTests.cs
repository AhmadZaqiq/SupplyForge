using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Contracts.InvoiceGeneration;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Notifications;
using SupplyForge.Shared.Outbox;

namespace SupplyForge.Finance.UnitTests;

/// <summary>
/// Unit tests for InvoiceGenerationService (B1: FIN-027…039, FIN-029a).
/// Uses the EF InMemory provider. Requirement IDs are included in every
/// test name (NFR-051).
/// </summary>
public sealed class InvoiceGenerationServiceTests
{
    private static FinanceDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<FinanceDbContext>()
            .UseInMemoryDatabase($"finance-{Guid.NewGuid():N}")
            .Options;
        return new FinanceDbContext(options, SystemBranchScope.Create());
    }

    private static InvoiceGenerationService BuildService(
        FinanceDbContext db,
        FakeNotificationStore notificationStore,
        FakeBranchGuard branchGuard,
        FakePermissionResolver? permissionResolver = null,
        FakeAuditWriter? auditWriter = null)
    {
        return new InvoiceGenerationService(
            db,
            new FakeCurrentUser(Guid.NewGuid()),
            permissionResolver ?? new FakePermissionResolver(),
            new FakeCorrelationIdProvider(),
            new FakeIdempotencyStore(),
            new FakeOutbox(),
            new FakeSessionFactory(),
            branchGuard,
            auditWriter ?? new FakeAuditWriter());
    }

    #region FIN-027: Invoice generation status machine

    [Fact]
    public async Task FIN_027_CreateFromDispatch_CreatesNotStartedRow()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId));

        var id = await service.CreateFromDispatchAsync(
            Guid.NewGuid(), Guid.NewGuid(), branchId, Guid.NewGuid());

        var gen = await db.InvoiceGenerations.FirstAsync(g => g.Id == id);
        Assert.Equal(InvoiceGenerationStatus.NotStarted, gen.Status);
        Assert.Equal(branchId, gen.BranchId);
        Assert.Null(gen.CustomerInvoiceId);
        Assert.Null(gen.SkipReason);
    }

    [Fact]
    public async Task FIN_027_ProcessGeneration_NotStartedToAwaitingInvoice()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId));

        var dispatchId = Guid.NewGuid();
        var genId = await service.CreateFromDispatchAsync(
            dispatchId, Guid.NewGuid(), branchId, Guid.NewGuid());

        await service.ProcessGenerationAsync(genId);

        var gen = await db.InvoiceGenerations.FirstAsync(g => g.Id == genId);
        Assert.Equal(InvoiceGenerationStatus.AwaitingInvoice, gen.Status);
        Assert.Null(gen.CustomerInvoiceId);
    }

    [Fact]
    public async Task FIN_027_ProcessGeneration_Idempotent_SameKey_Noop()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId));

        var genId = await service.CreateFromDispatchAsync(
            Guid.NewGuid(), Guid.NewGuid(), branchId, Guid.NewGuid());

        await service.ProcessGenerationAsync(genId);
        await service.ProcessGenerationAsync(genId); // same idempotency key → no-op

        var gen = await db.InvoiceGenerations.FirstAsync(g => g.Id == genId);
        Assert.Equal(InvoiceGenerationStatus.AwaitingInvoice, gen.Status);
        Assert.Null(gen.CustomerInvoiceId);
        int attempts = await db.InvoiceGenerationAttempts.CountAsync(a => a.InvoiceGenerationId == genId);
        Assert.Equal(1, attempts); // only one attempt recorded
        var attempt = await db.InvoiceGenerationAttempts.SingleAsync(a => a.InvoiceGenerationId == genId);
        Assert.Equal("Processed", attempt.Status); // not "Succeeded" — CustomerInvoice not linked
    }

    [Fact]
    public async Task FIN_027_ProcessGeneration_NotFound_Rejected()
    {
        await using var db = NewContext();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(Guid.NewGuid()));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ProcessGenerationAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task FIN_027_Process_AwaitingInvoice_AuditAction_IsNotSucceeded()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var auditWriter = new FakeAuditWriter();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId),
            auditWriter: auditWriter);

        var genId = await service.CreateFromDispatchAsync(
            Guid.NewGuid(), Guid.NewGuid(), branchId, Guid.NewGuid());

        await service.ProcessGenerationAsync(genId);

        var gen = await db.InvoiceGenerations.FirstAsync(g => g.Id == genId);
        Assert.Equal(InvoiceGenerationStatus.AwaitingInvoice, gen.Status);
        Assert.Contains("InvoiceGenerationAwaitingInvoice", auditWriter.Actions);
        Assert.DoesNotContain("InvoiceGenerationSucceeded", auditWriter.Actions);
    }

    [Fact]
    public void FIN_027_MarkSucceeded_WithoutInvoiceId_Rejected()
    {
        var generation = new InvoiceGeneration
        {
            Id = Guid.NewGuid(),
            DispatchId = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = Guid.NewGuid(),
            CustomerId = Guid.NewGuid(),
            Status = InvoiceGenerationStatus.AwaitingInvoice,
            CustomerInvoiceId = null,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

        var ex = Assert.Throws<InvalidOperationException>(() => generation.MarkSucceeded());

        Assert.Contains("CustomerInvoiceId", ex.Message);
        Assert.Equal(InvoiceGenerationStatus.AwaitingInvoice, generation.Status);
    }

    #endregion

    #region FIN-028: Idempotency — one row per DispatchId

    [Fact]
    public async Task FIN_028_CreateFromDispatch_Idempotent_SameDispatch()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId));

        var dispatchId = Guid.NewGuid();
        var soId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var id1 = await service.CreateFromDispatchAsync(
            dispatchId, soId, branchId, customerId);
        var id2 = await service.CreateFromDispatchAsync(
            dispatchId, soId, branchId, customerId);

        Assert.Equal(id1, id2);

        int count = await db.InvoiceGenerations.CountAsync(g => g.DispatchId == dispatchId);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task FIN_028_CreateFromDispatch_DifferentDispatch_DifferentRows()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId));

        var id1 = await service.CreateFromDispatchAsync(
            Guid.NewGuid(), Guid.NewGuid(), branchId, Guid.NewGuid());
        var id2 = await service.CreateFromDispatchAsync(
            Guid.NewGuid(), Guid.NewGuid(), branchId, Guid.NewGuid());

        Assert.NotEqual(id1, id2);
        Assert.Equal(2, await db.InvoiceGenerations.CountAsync());
    }

    #endregion

    #region FIN-029a: Skipped status

    [Fact]
    public async Task FIN_029a_SkipGeneration_SetsSkippedWithReason()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId));

        var dispatchId = Guid.NewGuid();
        await service.CreateFromDispatchAsync(
            dispatchId, Guid.NewGuid(), branchId, Guid.NewGuid());

        await service.SkipGenerationAsync(
            dispatchId, "non_billable", "Customer is tax-exempt per contract");

        var gen = await db.InvoiceGenerations.FirstAsync(g => g.DispatchId == dispatchId);
        Assert.Equal(InvoiceGenerationStatus.Skipped, gen.Status);
        Assert.Equal("non_billable", gen.SkipReason);
        Assert.Equal("Customer is tax-exempt per contract", gen.SkipComment);
    }

    [Fact]
    public async Task FIN_029a_SkipGeneration_EmptyReason_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId));

        var dispatchId = Guid.NewGuid();
        await service.CreateFromDispatchAsync(
            dispatchId, Guid.NewGuid(), branchId, Guid.NewGuid());

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.SkipGenerationAsync(dispatchId, "", "comment"));
    }

    [Fact]
    public async Task FIN_029a_SkipGeneration_EmptyComment_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId));

        var dispatchId = Guid.NewGuid();
        await service.CreateFromDispatchAsync(
            dispatchId, Guid.NewGuid(), branchId, Guid.NewGuid());

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.SkipGenerationAsync(dispatchId, "reason", ""));
    }

    [Fact]
    public async Task FIN_029a_SkipGeneration_Succeeded_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId),
            new FakePermissionResolver { GrantAll = true });

        var dispatchId = Guid.NewGuid();
        await service.CreateFromDispatchAsync(
            dispatchId, Guid.NewGuid(), branchId, Guid.NewGuid());

        var gen = await db.InvoiceGenerations.FirstAsync(g => g.DispatchId == dispatchId);
        gen.Status = InvoiceGenerationStatus.Succeeded;
        gen.CustomerInvoiceId = Guid.NewGuid();
        gen.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SkipGenerationAsync(dispatchId, "non_billable", "comment"));

        Assert.Contains("Cannot skip a Succeeded invoice generation", ex.Message);

        var unchanged = await db.InvoiceGenerations.FirstAsync(g => g.DispatchId == dispatchId);
        Assert.Equal(InvoiceGenerationStatus.Succeeded, unchanged.Status);
        Assert.NotNull(unchanged.CustomerInvoiceId);
        Assert.Null(unchanged.SkipReason);
        Assert.Null(unchanged.SkipComment);
    }

    [Fact]
    public async Task FIN_029a_SkipGeneration_FromAwaitingInvoice_Allowed()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId),
            new FakePermissionResolver { GrantAll = true });

        var dispatchId = Guid.NewGuid();
        var genId = await service.CreateFromDispatchAsync(
            dispatchId, Guid.NewGuid(), branchId, Guid.NewGuid());

        await service.ProcessGenerationAsync(genId);

        var gen = await db.InvoiceGenerations.FirstAsync(g => g.Id == genId);
        Assert.Equal(InvoiceGenerationStatus.AwaitingInvoice, gen.Status);

        await service.SkipGenerationAsync(dispatchId, "non_billable", "Tax-exempt customer");

        var skipped = await db.InvoiceGenerations.FirstAsync(g => g.DispatchId == dispatchId);
        Assert.Equal(InvoiceGenerationStatus.Skipped, skipped.Status);
        Assert.Equal("non_billable", skipped.SkipReason);
        Assert.Equal("Tax-exempt customer", skipped.SkipComment);
    }

    #endregion

    #region Branch guard (BRN-010)

    [Fact]
    public async Task FIN_027_CreateFromDispatch_BranchGuard_OutsideScope_Rejected()
    {
        await using var db = NewContext();
        var accessibleBranch = Guid.NewGuid();
        var inaccessibleBranch = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(),
            new FakeBranchGuard(accessibleBranch));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateFromDispatchAsync(
                Guid.NewGuid(), Guid.NewGuid(), inaccessibleBranch, Guid.NewGuid()));
    }

    #endregion

    #region FIN-038: Retry permission check

    [Fact]
    public async Task FIN_038_RetryGeneration_WithoutPermission_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var permissionResolver = new FakePermissionResolver { GrantAll = false };
        var service = new InvoiceGenerationService(
            db,
            new FakeCurrentUser(Guid.NewGuid()),
            permissionResolver,
            new FakeCorrelationIdProvider(),
            new FakeIdempotencyStore(),
            new FakeOutbox(),
            new FakeSessionFactory(),
            new FakeBranchGuard(branchId),
            new FakeAuditWriter());

        var dispatchId = Guid.NewGuid();
        await service.CreateFromDispatchAsync(
            dispatchId, Guid.NewGuid(), branchId, Guid.NewGuid());

        // First process to Failed state — directly manipulate for test
        var gen = await db.InvoiceGenerations.FirstAsync(g => g.DispatchId == dispatchId);
        gen.Status = InvoiceGenerationStatus.Failed;
        gen.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RetryGenerationAsync(dispatchId));
    }

    [Fact]
    public async Task FIN_038_RetryGeneration_WithPermission_ResultsInAwaitingInvoice()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(
            db, new FakeNotificationStore(), new FakeBranchGuard(branchId),
            new FakePermissionResolver { GrantAll = true });

        var dispatchId = Guid.NewGuid();
        await service.CreateFromDispatchAsync(
            dispatchId, Guid.NewGuid(), branchId, Guid.NewGuid());

        var gen = await db.InvoiceGenerations.FirstAsync(g => g.DispatchId == dispatchId);
        gen.Status = InvoiceGenerationStatus.Failed;
        gen.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();

        await service.RetryGenerationAsync(dispatchId);

        var retried = await db.InvoiceGenerations.FirstAsync(g => g.DispatchId == dispatchId);
        Assert.Equal(InvoiceGenerationStatus.AwaitingInvoice, retried.Status);
        Assert.Null(retried.CustomerInvoiceId);
    }

    #endregion

    #region FIN-029a: Skip permission check

    [Fact]
    public async Task FIN_029a_SkipGeneration_WithoutPermission_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var permissionResolver = new FakePermissionResolver { GrantAll = false };
        var service = new InvoiceGenerationService(
            db,
            new FakeCurrentUser(Guid.NewGuid()),
            permissionResolver,
            new FakeCorrelationIdProvider(),
            new FakeIdempotencyStore(),
            new FakeOutbox(),
            new FakeSessionFactory(),
            new FakeBranchGuard(branchId),
            new FakeAuditWriter());

        var dispatchId = Guid.NewGuid();
        await service.CreateFromDispatchAsync(
            dispatchId, Guid.NewGuid(), branchId, Guid.NewGuid());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SkipGenerationAsync(dispatchId, "non_billable", "comment"));
    }

    [Fact]
    public async Task FIN_029a_SkipGeneration_WithPermission_Succeeds()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(
            db, new FakeNotificationStore(), new FakeBranchGuard(branchId),
            new FakePermissionResolver { GrantAll = true });

        var dispatchId = Guid.NewGuid();
        await service.CreateFromDispatchAsync(
            dispatchId, Guid.NewGuid(), branchId, Guid.NewGuid());

        await service.SkipGenerationAsync(dispatchId, "non_billable", "Tax-exempt customer");

        var gen = await db.InvoiceGenerations.FirstAsync(g => g.DispatchId == dispatchId);
        Assert.Equal(InvoiceGenerationStatus.Skipped, gen.Status);
        Assert.Equal("non_billable", gen.SkipReason);
        Assert.Equal("Tax-exempt customer", gen.SkipComment);
    }

    #endregion

    #region FIN-020: Dispatch snapshot validation (INC2)

    private static DispatchLineSnapshot Snapshot(Guid? salesOrderLineId = null, decimal qty = 1m) =>
        new(salesOrderLineId ?? Guid.NewGuid(), Guid.NewGuid(), qty, 10m, 0m, 8m);

    [Fact]
    public async Task FIN_020_CreateFromDispatch_EmptySnapshot_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateFromDispatchAsync(
                Guid.NewGuid(), Guid.NewGuid(), branchId, Guid.NewGuid(),
                Array.Empty<DispatchLineSnapshot>()));

        Assert.Contains("FIN-020", ex.Message);
        Assert.False(await db.InvoiceGenerations.AnyAsync());
    }

    [Fact]
    public async Task FIN_020_CreateFromDispatch_DuplicateSnapshotLine_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId));
        var sharedLineId = Guid.NewGuid();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateFromDispatchAsync(
                Guid.NewGuid(), Guid.NewGuid(), branchId, Guid.NewGuid(),
                [Snapshot(sharedLineId), Snapshot(sharedLineId)]));

        Assert.Contains("FIN-020", ex.Message);
        Assert.False(await db.InvoiceGenerations.AnyAsync());
    }

    [Fact]
    public async Task FIN_020_CreateFromDispatch_NonPositiveSnapshotQty_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateFromDispatchAsync(
                Guid.NewGuid(), Guid.NewGuid(), branchId, Guid.NewGuid(),
                [Snapshot(qty: 0m)]));

        Assert.Contains("FIN-020", ex.Message);
        Assert.False(await db.InvoiceGenerations.AnyAsync());
    }

    #endregion

    #region Fakes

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

    private sealed class FakeIdempotencyStore : IIdempotencyStore
    {
        private readonly Dictionary<string, (string Hash, string Status)> _rows = new();

        public Task<IdempotencyClaimResult> TryClaimAsync(
            string key, string payloadHash, CancellationToken cancellationToken = default)
        {
            if (_rows.TryGetValue(key, out var existing))
            {
                if (existing.Hash != payloadHash)
                {
                    return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.PayloadMismatch));
                }
                return Task.FromResult(new IdempotencyClaimResult(
                    existing.Status == "Completed" ? IdempotencyClaimStatus.AlreadyCompleted : IdempotencyClaimStatus.InProgress));
            }

            _rows[key] = (payloadHash, "InProgress");
            return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.Claimed));
        }

        public Task CompleteAsync(string key, string? responseSnapshotJson, CancellationToken cancellationToken = default)
        {
            _rows[key] = (_rows[key].Hash, "Completed");
            return Task.CompletedTask;
        }

        public Task ReleaseAsync(string key, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class FakeOutbox : IOutbox
    {
        public Task EnqueueAsync(
            string eventType, string payloadJson, int version,
            string? correlationId, Guid? causationId = null,
            string? branchId = null,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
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
        public List<string> Actions { get; } = new();

        public Task WriteAsync(
            string actorType, string? actorId, string action, string? entityType,
            string? entityId, string? branchId, string? detailsJson,
            CancellationToken cancellationToken = default)
        {
            Actions.Add(action);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeNotificationStore : INotificationStore
    {
        public Task<Guid> RaiseAsync(
            string notificationType, string? userId, string? branchId,
            string title, string body, string? link,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Guid.NewGuid());

        public Task MarkReadAsync(Guid notificationId, string userId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<NotificationItem>> ListVisibleToUserAsync(
            Guid userId, int limit, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<NotificationItem>>(Array.Empty<NotificationItem>());

        public Task<bool> TryClaimDeliveryAttemptAsync(
            Guid notificationId, int expectedAttempts, DateTimeOffset leaseUntil,
            CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task RecordDeliveryAttemptAsync(
            Guid notificationId, bool succeeded, int attempts, string? error,
            DateTimeOffset? nextAttemptAt, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<NotificationDeliveryItem>> ListDueForDeliveryAsync(
            int limit, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<NotificationDeliveryItem>>(Array.Empty<NotificationDeliveryItem>());

        public Task<NotificationMarkSentResult> MarkSentManuallyAsync(
            Guid notificationId, CancellationToken cancellationToken = default) =>
            Task.FromResult(NotificationMarkSentResult.NotFound);
    }

    #endregion
}
