using Microsoft.EntityFrameworkCore;
using SupplyForge.Host.Data;
using SupplyForge.PlatformCore.Domain;
using SupplyForge.PlatformCore.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Services;
using SupplyForge.Shared.Notifications;

namespace SupplyForge.PlatformCore.IntegrationTests;

/// <summary>
/// NFR-023: GET /api/v1/notifications (Mine) is offset-paged — 1-based page,
/// default size 20, max 100, deterministic order (CreatedAt desc, then Id),
/// stable across pages (no dup/gap), correct last/empty pages and pre-paging
/// total, and subject scope (broadcast + own only). Service-level against a
/// throwaway SQL Server (NFR-050); the HTTP envelope is proven by
/// NotificationDeliveryHttpTests.GetItemAsync / HttpAuthMatrixTests.PLT_050.
/// </summary>
public class NFR_023_NotificationsMinePagingTests : IAsyncLifetime
{
    private string _dbName = string.Empty;

    public async Task InitializeAsync()
    {
        try
        {
            _dbName = ThrowawayDatabase.NewName("PlatNotifyNfr023");
            await ThrowawayDatabase.CreateClonedAsync(_dbName);
        }
        catch
        {
            await ThrowawayDatabase.CleanupAfterFailedInitializeAsync(_dbName);
            throw;
        }
    }

    public async Task DisposeAsync() => await ThrowawayDatabase.DropAsync(_dbName);

    private const int SeededVisible = 25;
    private const int SeededOtherUserPrivate = 5;

    private async Task<(PlatformSharedServices Store, List<Guid> ExpectedVisible, Guid UserId)> SeedAsync(PlatformCoreDbContext db)
    {
        var userId = Guid.NewGuid();
        var otherUserId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var rows = new List<Notification>();
        var expected = new List<Guid>();

        // 20 broadcast (newest first) + 5 owned by the caller = 25 visible.
        for (var i = 0; i < 20; i++)
        {
            var n = new Notification
            {
                Id = Guid.NewGuid(),
                NotificationType = "broadcast",
                Title = $"broadcast {i}",
                Body = "b",
                UserId = null,
                CreatedAt = now.AddMinutes(-i),
                DeliveryStatus = NotificationDeliveryStatus.Pending,
            };
            rows.Add(n);
            expected.Add(n.Id);
        }

        for (var i = 0; i < 5; i++)
        {
            var n = new Notification
            {
                Id = Guid.NewGuid(),
                NotificationType = "owned",
                Title = $"owned {i}",
                Body = "o",
                UserId = userId,
                CreatedAt = now.AddMinutes(-(20 + i)),
                DeliveryStatus = NotificationDeliveryStatus.Pending,
            };
            rows.Add(n);
            expected.Add(n.Id);
        }

        // 5 private to another user — excluded from the total and every page.
        for (var i = 0; i < SeededOtherUserPrivate; i++)
        {
            rows.Add(new Notification
            {
                Id = Guid.NewGuid(),
                NotificationType = "private",
                Title = $"private {i}",
                Body = "p",
                UserId = otherUserId,
                CreatedAt = now.AddMinutes(-(30 + i)),
                DeliveryStatus = NotificationDeliveryStatus.Pending,
            });
        }

        await db.Notifications.AddRangeAsync(rows);
        await db.SaveChangesAsync();

        var store = new PlatformSharedServices(db, TimeProvider.System);
        return (store, expected, userId);
    }

    [Fact]
    public async Task NFR_023_Notifications_DefaultPage20_TotalAndScopeFilter()
    {
        await using var db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        var (store, expected, userId) = await SeedAsync(db);

        var page = await store.ListVisibleToUserAsync(userId, 1, Paging.DefaultPageSize);

        Assert.Equal(Paging.DefaultPageSize, page.PageSize);
        Assert.Equal(SeededVisible, page.TotalCount);
        Assert.Equal(Paging.DefaultPageSize, page.Items.Count);
        Assert.Equal(expected.Take(Paging.DefaultPageSize), page.Items.Select(i => i.Id));
        // Scope: the other user's private rows are not in the total.
        Assert.NotEqual(SeededVisible + SeededOtherUserPrivate, page.TotalCount);
    }

    [Fact]
    public async Task NFR_023_Notifications_Max100Allowed_101Rejected_AndInvalidPage()
    {
        await using var db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        var (store, _, userId) = await SeedAsync(db);

        var maxPage = await store.ListVisibleToUserAsync(userId, 1, Paging.MaxPageSize);
        Assert.Equal(Paging.MaxPageSize, maxPage.PageSize);
        Assert.Equal(SeededVisible, maxPage.Items.Count);
        Assert.Equal(SeededVisible, maxPage.TotalCount);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            async () => await store.ListVisibleToUserAsync(userId, 1, Paging.MaxPageSize + 1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            async () => await store.ListVisibleToUserAsync(userId, 0, 20));
    }

    [Fact]
    public async Task NFR_023_Notifications_StableAcrossPages_NoDupOrGap_LastAndEmpty()
    {
        await using var db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        var (store, expected, userId) = await SeedAsync(db);
        var pageSize = 20;

        var collected = new List<Guid>();
        for (var page = 1; (page - 1) * pageSize < expected.Count; page++)
        {
            var p = await store.ListVisibleToUserAsync(userId, page, pageSize);
            collected.AddRange(p.Items.Select(i => i.Id));
            Assert.Equal(expected.Count, p.TotalCount);
        }

        // Concatenating pages equals the full ordered visible list, no dup/gap.
        Assert.Equal(expected, collected);

        // Last page is partial (5), total still 25.
        var last = await store.ListVisibleToUserAsync(userId, 2, pageSize);
        Assert.Equal(5, last.Items.Count);
        Assert.Equal(expected.Count, last.TotalCount);

        // Page beyond the last is empty but keeps the total.
        var beyond = await store.ListVisibleToUserAsync(userId, 3, pageSize);
        Assert.Empty(beyond.Items);
        Assert.Equal(expected.Count, beyond.TotalCount);
    }
}