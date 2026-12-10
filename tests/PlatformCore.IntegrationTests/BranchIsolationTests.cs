using Microsoft.EntityFrameworkCore;
using SupplyForge.PlatformCore.Domain;
using SupplyForge.PlatformCore.Infrastructure.Data;

namespace SupplyForge.PlatformCore.IntegrationTests;

/// <summary>
/// BRN-011…014 branch isolation foundation for A0.
/// UserBranchScope is Platform-owned; Master Data owns Branch entities later (A1).
/// Tests run against a throwaway database (never the shared dev database).
/// </summary>
public class BranchIsolationTests : IAsyncLifetime
{
    private string _dbName = string.Empty;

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
        _dbName = ThrowawayDatabase.NewName("PlatBranch");
        await ThrowawayDatabase.CreateClonedAsync(_dbName);
    }

    public async Task DisposeAsync()
    {
        await ThrowawayDatabase.DropAsync(_dbName);
    }

    [Fact]
    public async Task BRN_011_UserBranchScope_StoresScopedBranches()
    {
        await using var db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        var userId = Guid.NewGuid();
        var branchA = Guid.NewGuid();
        var branchB = Guid.NewGuid();

        db.Users.Add(new User
        {
            Id = userId,
            UserName = $"brn_{userId:N}"[..20],
            Email = $"{userId:N}@test.local",
            PasswordHash = "x",
            DisplayName = "BRN User",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        db.UserBranchScopes.AddRange(
            new UserBranchScope { Id = Guid.NewGuid(), UserId = userId, BranchId = branchA, CreatedAt = DateTimeOffset.UtcNow },
            new UserBranchScope { Id = Guid.NewGuid(), UserId = userId, BranchId = branchB, CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();

        await using var db2 = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        var scopes = await db2.UserBranchScopes
            .Where(x => x.UserId == userId)
            .Select(x => x.BranchId)
            .ToListAsync();

        Assert.Equal(2, scopes.Count);
        Assert.Contains(branchA, scopes);
        Assert.Contains(branchB, scopes);

        // Isolation: another user's scopes are not visible under this user's filter.
        var otherUser = Guid.NewGuid();
        var otherScopes = await db2.UserBranchScopes
            .Where(x => x.UserId == otherUser)
            .ToListAsync();
        Assert.Empty(otherScopes);

        db2.UserBranchScopes.RemoveRange(db2.UserBranchScopes.Where(x => x.UserId == userId));
        var user = await db2.Users.FirstAsync(x => x.Id == userId);
        db2.Users.Remove(user);
        await db2.SaveChangesAsync();
    }

    [Fact]
    public async Task BRN_012_UserBranchScope_UniquePerUserBranch()
    {
        await using var db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        var userId = Guid.NewGuid();
        var branchId = Guid.NewGuid();

        db.Users.Add(new User
        {
            Id = userId,
            UserName = $"brn2_{userId:N}"[..20],
            Email = $"{userId:N}@test.local",
            PasswordHash = "x",
            DisplayName = "BRN2",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        db.UserBranchScopes.Add(new UserBranchScope
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            BranchId = branchId,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        // Duplicate (UserId, BranchId) must violate unique index.
        db.UserBranchScopes.Add(new UserBranchScope
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            BranchId = branchId,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());

        await using var db2 = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        db2.UserBranchScopes.RemoveRange(db2.UserBranchScopes.Where(x => x.UserId == userId));
        var user = await db2.Users.FirstAsync(x => x.Id == userId);
        db2.Users.Remove(user);
        await db2.SaveChangesAsync();
    }
}
