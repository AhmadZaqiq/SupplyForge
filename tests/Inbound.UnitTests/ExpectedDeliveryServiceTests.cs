using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Inbound.Domain;
using SupplyForge.Inbound.Infrastructure.Data;
using SupplyForge.Inbound.Infrastructure.Services;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Notifications;

namespace SupplyForge.Inbound.UnitTests;

/// <summary>
/// Unit tests for ExpectedDeliveryService (INB-002). Uses the EF InMemory provider.
/// Requirement IDs are included in every test name (NFR-051).
/// </summary>
public sealed class ExpectedDeliveryServiceTests
{
    private static InboundDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<InboundDbContext>()
            .UseInMemoryDatabase($"inbound-ed-svc-{Guid.NewGuid():N}")
            .Options;
        return new InboundDbContext(options, SystemBranchScope.Create());
    }

    private static ExpectedDeliveryService BuildService(
        InboundDbContext db,
        FakeNotificationStore notificationStore,
        FakeBranchGuard branchGuard)
    {
        return new ExpectedDeliveryService(
            db,
            new FakeCurrentUser(Guid.NewGuid()),
            notificationStore,
            branchGuard,
            new FakeAuditWriter());
    }

    #region INB-002: Past-expected deliveries flagged; buyer notified

    [Fact]
    public async Task INB_002_CheckPastDue_RaisesNotificationForPastDueOpenDelivery()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var notificationStore = new FakeNotificationStore();
        var branchGuard = new FakeBranchGuard(branchId);
        var service = BuildService(db, notificationStore, branchGuard);

        db.ExpectedDeliveries.Add(new ExpectedDelivery
        {
            Id = Guid.NewGuid(),
            PurchaseOrderId = Guid.NewGuid(),
            BranchId = branchId,
            ExpectedDate = DateTimeOffset.UtcNow.AddDays(-1),
            WarehouseId = Guid.NewGuid(),
            SupplierId = Guid.NewGuid(),
            Status = ExpectedDeliveryStatus.Open,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        int notified = await service.CheckPastDueDeliveriesAsync();

        Assert.Equal(1, notified);
        Assert.Single(notificationStore.Raised);
        Assert.Equal("ExpectedDeliveryPastDue", notificationStore.Raised[0].NotificationType);
        Assert.Equal(branchId.ToString(), notificationStore.Raised[0].BranchId);
        Assert.Contains("past due", notificationStore.Raised[0].Title, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task INB_002_CheckPastDue_NoNotificationForFutureDelivery()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var notificationStore = new FakeNotificationStore();
        var branchGuard = new FakeBranchGuard(branchId);
        var service = BuildService(db, notificationStore, branchGuard);

        db.ExpectedDeliveries.Add(new ExpectedDelivery
        {
            Id = Guid.NewGuid(),
            PurchaseOrderId = Guid.NewGuid(),
            BranchId = branchId,
            ExpectedDate = DateTimeOffset.UtcNow.AddDays(3),
            WarehouseId = Guid.NewGuid(),
            SupplierId = Guid.NewGuid(),
            Status = ExpectedDeliveryStatus.Open,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        int notified = await service.CheckPastDueDeliveriesAsync();

        Assert.Equal(0, notified);
        Assert.Empty(notificationStore.Raised);
    }

    [Fact]
    public async Task INB_002_CheckPastDue_NoNotificationForClosedDelivery()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var notificationStore = new FakeNotificationStore();
        var branchGuard = new FakeBranchGuard(branchId);
        var service = BuildService(db, notificationStore, branchGuard);

        db.ExpectedDeliveries.Add(new ExpectedDelivery
        {
            Id = Guid.NewGuid(),
            PurchaseOrderId = Guid.NewGuid(),
            BranchId = branchId,
            ExpectedDate = DateTimeOffset.UtcNow.AddDays(-1),
            WarehouseId = Guid.NewGuid(),
            SupplierId = Guid.NewGuid(),
            Status = ExpectedDeliveryStatus.Closed,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        int notified = await service.CheckPastDueDeliveriesAsync();

        Assert.Equal(0, notified);
        Assert.Empty(notificationStore.Raised);
    }

    [Fact]
    public async Task INB_002_CheckPastDue_NoNotificationForCancelledDelivery()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var notificationStore = new FakeNotificationStore();
        var branchGuard = new FakeBranchGuard(branchId);
        var service = BuildService(db, notificationStore, branchGuard);

        db.ExpectedDeliveries.Add(new ExpectedDelivery
        {
            Id = Guid.NewGuid(),
            PurchaseOrderId = Guid.NewGuid(),
            BranchId = branchId,
            ExpectedDate = DateTimeOffset.UtcNow.AddDays(-1),
            WarehouseId = Guid.NewGuid(),
            SupplierId = Guid.NewGuid(),
            Status = ExpectedDeliveryStatus.Cancelled,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        int notified = await service.CheckPastDueDeliveriesAsync();

        Assert.Equal(0, notified);
        Assert.Empty(notificationStore.Raised);
    }

    [Fact]
    public async Task INB_002_CheckPastDue_MultiplePastDue_RaisesOnePerDelivery()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var notificationStore = new FakeNotificationStore();
        var branchGuard = new FakeBranchGuard(branchId);
        var service = BuildService(db, notificationStore, branchGuard);

        db.ExpectedDeliveries.Add(new ExpectedDelivery
        {
            Id = Guid.NewGuid(),
            PurchaseOrderId = Guid.NewGuid(),
            BranchId = branchId,
            ExpectedDate = DateTimeOffset.UtcNow.AddDays(-1),
            WarehouseId = Guid.NewGuid(),
            SupplierId = Guid.NewGuid(),
            Status = ExpectedDeliveryStatus.Open,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        db.ExpectedDeliveries.Add(new ExpectedDelivery
        {
            Id = Guid.NewGuid(),
            PurchaseOrderId = Guid.NewGuid(),
            BranchId = branchId,
            ExpectedDate = DateTimeOffset.UtcNow.AddDays(-2),
            WarehouseId = Guid.NewGuid(),
            SupplierId = Guid.NewGuid(),
            Status = ExpectedDeliveryStatus.Open,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        int notified = await service.CheckPastDueDeliveriesAsync();

        Assert.Equal(2, notified);
        Assert.Equal(2, notificationStore.Raised.Count);
    }

    [Fact]
    public async Task INB_002_CheckPastDue_BranchGuardEnforced()
    {
        await using var db = NewContext();
        var accessibleBranchId = Guid.NewGuid();
        var inaccessibleBranchId = Guid.NewGuid();
        var notificationStore = new FakeNotificationStore();
        var branchGuard = new FakeBranchGuard(accessibleBranchId);
        var service = BuildService(db, notificationStore, branchGuard);

        db.ExpectedDeliveries.Add(new ExpectedDelivery
        {
            Id = Guid.NewGuid(),
            PurchaseOrderId = Guid.NewGuid(),
            BranchId = inaccessibleBranchId,
            ExpectedDate = DateTimeOffset.UtcNow.AddDays(-1),
            WarehouseId = Guid.NewGuid(),
            SupplierId = Guid.NewGuid(),
            Status = ExpectedDeliveryStatus.Open,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CheckPastDueDeliveriesAsync());

        Assert.Empty(notificationStore.Raised);
    }

    #endregion

    #region Fakes

    private sealed class FakeCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserId => userId;
        public bool IsAuthenticated => true;
    }

    private sealed class FakeBranchGuard(Guid accessibleBranchId) : IBranchGuard
    {
        public bool CanAccessAllBranches => false;

        public bool CanAccess(Guid branchId) => branchId == accessibleBranchId;

        public void RequireAccess(Guid branchId)
        {
            if (!CanAccess(branchId))
            {
                throw new InvalidOperationException($"Branch {branchId} is not accessible.");
            }
        }

        public bool TryRequireAccess(Guid branchId) => CanAccess(branchId);
    }

    private sealed class FakeAuditWriter : IAuditWriter
    {
        public Task WriteAsync(
            string actorType,
            string? actorId,
            string action,
            string? entityType,
            string? entityId,
            string? branchId,
            string? detailsJson,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class FakeNotificationStore : INotificationStore
    {
        public List<(string NotificationType, string? UserId, string? BranchId, string Title, string Body, string? Link)> Raised { get; } = new();

        public Task<Guid> RaiseAsync(
            string notificationType,
            string? userId,
            string? branchId,
            string title,
            string body,
            string? link,
            CancellationToken cancellationToken = default)
        {
            Raised.Add((notificationType, userId, branchId, title, body, link));
            return Task.FromResult(Guid.NewGuid());
        }

        public Task MarkReadAsync(Guid notificationId, string userId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<PagedResult<NotificationItem>> ListVisibleToUserAsync(
            Guid userId, int page, int pageSize, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PagedResult<NotificationItem>(Array.Empty<NotificationItem>(), 0, page, pageSize));

        public Task<bool> TryClaimDeliveryAttemptAsync(
            Guid notificationId, int expectedAttempts, DateTimeOffset leaseUntil,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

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
