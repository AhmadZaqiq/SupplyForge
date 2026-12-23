using Microsoft.EntityFrameworkCore;
using SupplyForge.Inbound.Domain;
using SupplyForge.Inbound.Infrastructure.Data;
using SupplyForge.Inbound.Infrastructure.Services;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Notifications;

namespace SupplyForge.Inbound.IntegrationTests;

/// <summary>
/// Integration tests for the Inbound module (INB-001). Uses a throwaway SQL
/// Server database per test class — the shared development database is never
/// modified. Requirement IDs are included in every test name (NFR-051).
/// </summary>
public sealed class ExpectedDeliveryIntegrationTests : IAsyncLifetime
{
    private readonly string _dbName;
    private InboundDbContext _db = null!;

    public ExpectedDeliveryIntegrationTests()
    {
        _dbName = ThrowawayDatabase.NewName("Inbound");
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
        _db = new InboundDbContext(ThrowawayDatabase.Inbound(_dbName), SystemBranchScope.Create());
        await _db.Database.MigrateAsync();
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
    public async Task INB_001_Integration_SaveAndQueryExpectedDelivery()
    {
        var delivery = new ExpectedDelivery
        {
            Id = Guid.NewGuid(),
            PurchaseOrderId = Guid.NewGuid(),
            BranchId = Guid.NewGuid(),
            ExpectedDate = DateTimeOffset.UtcNow.AddDays(3),
            WarehouseId = Guid.NewGuid(),
            SupplierId = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow,
            Lines =
            {
                new ExpectedDeliveryLine
                {
                    Id = Guid.NewGuid(),
                    ProductId = Guid.NewGuid(),
                    ExpectedQty = 10m,
                    ReceivedQty = 0m,
                    Unit = "EA",
                },
            },
        };
        _db.ExpectedDeliveries.Add(delivery);
        await _db.SaveChangesAsync();

        var saved = await _db.ExpectedDeliveries
            .Include(d => d.Lines)
            .FirstAsync(d => d.Id == delivery.Id);
        Assert.Equal(ExpectedDeliveryStatus.Open, saved.Status);
        Assert.Single(saved.Lines);
        Assert.Equal(10m, saved.Lines.First().ExpectedQty);
    }

    [Fact]
    public async Task INB_001_Integration_ExpectedDeliveryStatusTransition()
    {
        var delivery = new ExpectedDelivery
        {
            Id = Guid.NewGuid(),
            PurchaseOrderId = Guid.NewGuid(),
            BranchId = Guid.NewGuid(),
            ExpectedDate = DateTimeOffset.UtcNow.AddDays(3),
            WarehouseId = Guid.NewGuid(),
            SupplierId = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow,
        };
        _db.ExpectedDeliveries.Add(delivery);
        await _db.SaveChangesAsync();

        var saved = await _db.ExpectedDeliveries.FirstAsync(d => d.Id == delivery.Id);
        saved.Status = ExpectedDeliveryStatus.Closed;
        saved.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync();

        var reloaded = await _db.ExpectedDeliveries.FirstAsync(d => d.Id == delivery.Id);
        Assert.Equal(ExpectedDeliveryStatus.Closed, reloaded.Status);
    }

    [Fact]
    public async Task INB_002_Integration_PastExpectedDelivery_IsPastExpectedTrue()
    {
        var delivery = new ExpectedDelivery
        {
            Id = Guid.NewGuid(),
            PurchaseOrderId = Guid.NewGuid(),
            BranchId = Guid.NewGuid(),
            ExpectedDate = DateTimeOffset.UtcNow.AddDays(-1),
            WarehouseId = Guid.NewGuid(),
            SupplierId = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow,
            Status = ExpectedDeliveryStatus.Open,
        };
        _db.ExpectedDeliveries.Add(delivery);
        await _db.SaveChangesAsync();

        var reloaded = await _db.ExpectedDeliveries.FirstAsync(d => d.Id == delivery.Id);
        Assert.True(reloaded.IsPastExpected);
    }

    [Fact]
    public async Task INB_002_Integration_FutureExpectedDelivery_IsPastExpectedFalse()
    {
        var delivery = new ExpectedDelivery
        {
            Id = Guid.NewGuid(),
            PurchaseOrderId = Guid.NewGuid(),
            BranchId = Guid.NewGuid(),
            ExpectedDate = DateTimeOffset.UtcNow.AddDays(3),
            WarehouseId = Guid.NewGuid(),
            SupplierId = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow,
            Status = ExpectedDeliveryStatus.Open,
        };
        _db.ExpectedDeliveries.Add(delivery);
        await _db.SaveChangesAsync();

        var reloaded = await _db.ExpectedDeliveries.FirstAsync(d => d.Id == delivery.Id);
        Assert.False(reloaded.IsPastExpected);
    }

    [Fact]
    public async Task INB_002_Integration_CheckPastDueDeliveries_RaisesNotification()
    {
        var branchId = Guid.NewGuid();
        var notificationStore = new FakeNotificationStore();
        var branchGuard = new FakeBranchGuard(branchId);
        var service = new ExpectedDeliveryService(
            _db,
            new FakeCurrentUser(Guid.NewGuid()),
            notificationStore,
            branchGuard,
            new FakeAuditWriter());

        // Past-due open delivery → should be notified
        _db.ExpectedDeliveries.Add(new ExpectedDelivery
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

        // Future open delivery → should NOT be notified
        _db.ExpectedDeliveries.Add(new ExpectedDelivery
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

        // Past-due closed delivery → should NOT be notified
        _db.ExpectedDeliveries.Add(new ExpectedDelivery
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

        await _db.SaveChangesAsync();

        int notified = await service.CheckPastDueDeliveriesAsync();

        Assert.Equal(1, notified);
        Assert.Single(notificationStore.Raised);
        Assert.Equal("ExpectedDeliveryPastDue", notificationStore.Raised[0].NotificationType);
        Assert.Equal(branchId.ToString(), notificationStore.Raised[0].BranchId);
    }
}

#region Fakes

internal sealed class FakeCurrentUser(Guid userId) : ICurrentUser
{
    public Guid? UserId => userId;
    public bool IsAuthenticated => true;
}

internal sealed class FakeBranchGuard(Guid accessibleBranchId) : IBranchGuard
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

internal sealed class FakeAuditWriter : IAuditWriter
{
    public Task WriteAsync(
        string actorType, string? actorId, string action, string? entityType,
        string? entityId, string? branchId, string? detailsJson,
        CancellationToken cancellationToken = default) => Task.CompletedTask;
}

internal sealed class FakeNotificationStore : INotificationStore
{
    public List<(string NotificationType, string? UserId, string? BranchId, string Title, string Body, string? Link)> Raised { get; } = new();

    public Task<Guid> RaiseAsync(
        string notificationType, string? userId, string? branchId,
        string title, string body, string? link,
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
