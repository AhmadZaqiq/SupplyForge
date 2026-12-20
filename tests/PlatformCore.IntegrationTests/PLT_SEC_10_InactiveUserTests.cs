using Microsoft.EntityFrameworkCore;
using SupplyForge.PlatformCore.Domain;
using SupplyForge.PlatformCore.Infrastructure.Application.Auth;
using SupplyForge.PlatformCore.Infrastructure.Data;
using Xunit;

namespace SupplyForge.PlatformCore.IntegrationTests;

/// <summary>
/// PLT-SEC-10: permissions are re-checked per request against current data;
/// an inactive user resolves no permissions even when a role grants them.
/// Tests run against a throwaway database (never the shared dev database).
/// Requirement IDs are included in every test name (NFR-051).
/// </summary>
public sealed class PLT_SEC_10_InactiveUserTests : IAsyncLifetime
{
    private string _dbName = string.Empty;
    private PlatformCoreDbContext _db = null!;
    private PermissionResolver _resolver = null!;
    private readonly Guid _activeUserId = Guid.NewGuid();
    private readonly Guid _inactiveUserId = Guid.NewGuid();
    private const string PermissionCode = "platform.test.sec10";

    public async Task InitializeAsync()
    {
        _dbName = ThrowawayDatabase.NewName("PlatSec10");
        await ThrowawayDatabase.CreateClonedAsync(_dbName);
        _db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        _resolver = new PermissionResolver(_db);

        _db.Users.AddRange(
            new User
            {
                Id = _activeUserId,
                UserName = "sec10-active",
                Email = "sec10-active@test.local",
                PasswordHash = "x",
                DisplayName = "Sec10 Active",
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
            },
            new User
            {
                Id = _inactiveUserId,
                UserName = "sec10-inactive",
                Email = "sec10-inactive@test.local",
                PasswordHash = "x",
                DisplayName = "Sec10 Inactive",
                IsActive = false,
                CreatedAt = DateTimeOffset.UtcNow,
            });
        await _db.SaveChangesAsync();

        // Grant the same permission to both users — IsActive is the only
        // difference, so it must be the deciding factor.
        await TestPermissionGrant.GrantToUserByUserNameAsync(
            ThrowawayDatabase.For(_dbName), "sec10-active", PermissionCode);
        await TestPermissionGrant.GrantToUserByUserNameAsync(
            ThrowawayDatabase.For(_dbName), "sec10-inactive", PermissionCode);
    }

    public async Task DisposeAsync()
    {
        _db.Dispose();
        await ThrowawayDatabase.DropAsync(_dbName);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task PLT_SEC_10_ActiveUser_WithGrantedPermission_ResolvesPermission()
    {
        Assert.True(await _resolver.HasPermissionAsync(_activeUserId, PermissionCode));
    }

    [Fact]
    public async Task PLT_SEC_10_InactiveUser_WithGrantedPermission_ResolvesNoPermissions()
    {
        Assert.False(await _resolver.HasPermissionAsync(_inactiveUserId, PermissionCode));
    }
}
