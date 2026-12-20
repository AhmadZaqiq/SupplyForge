using Microsoft.EntityFrameworkCore;
using SupplyForge.Host.Data;
using SupplyForge.PlatformCore.Application.Security;
using SupplyForge.PlatformCore.Domain;
using SupplyForge.PlatformCore.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.PlatformCore.Infrastructure.Services;
using SupplyForge.Shared.Data;
using Xunit;

namespace SupplyForge.PlatformCore.IntegrationTests;

/// <summary>
/// Integration tests for admin user lifecycle (MD-004, BRN-009, BRN-010, PLT-ROLE-3).
/// Tests run against a throwaway database (never the shared dev database).
/// Requirement IDs are included in every test name (NFR-051).
/// </summary>
public sealed class UserServiceTests : IAsyncLifetime
{
    private string _dbName = string.Empty;

    private static Guid CompanyAdminRoleId;
    private static Guid BranchManagerRoleId;
    private static Guid WarehouseManagerRoleId;

    private UserService _service = null!;
    private PlatformCoreDbContext _db = null!;
    private IDbSessionFactory _sessionFactory = null!;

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
        _dbName = ThrowawayDatabase.NewName("PlatUser");
        await ThrowawayDatabase.CreateClonedAsync(_dbName);

        _db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));

        // platform.Role rows are not created by migrations — they come from
        // PlatformCatalogueSeed (Host startup, or the throwaway helper). Make
        // the seed explicit here before any role lookup, never assuming the
        // clone carried it.
        await new PlatformCatalogueSeed(_db, TimeProvider.System).EnsureSeededAsync();

        // Look up seeded role ids from the catalogue
        CompanyAdminRoleId = LookupRoleId("company_administrator");
        BranchManagerRoleId = LookupRoleId("branch_manager");
        WarehouseManagerRoleId = LookupRoleId("warehouse_manager");

        // System scope for test setup (Q-E option a): seed/migration/background
        // jobs only — never from HTTP.
        var holder = new BranchScopeHolder { Scope = SystemBranchScope.Create() };
        _sessionFactory = new AmbientDbSessionFactory(_db);
        _service = new UserService(_db, holder.Scope, _sessionFactory);
    }

    public async Task DisposeAsync()
    {
        _db.Dispose();
        await ThrowawayDatabase.DropAsync(_dbName);
        await Task.CompletedTask;
    }

    private Guid LookupRoleId(string code)
    {
        // Synchronous lookup using a throwaway context; seeded roles must exist
        // in the throwaway database (PlatformCatalogueSeed runs at Host startup).
        using var db = new PlatformCoreDbContext(
            new DbContextOptionsBuilder<PlatformCoreDbContext>()
                .UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
                    sql.MigrationsHistoryTable("__EFMigrationsHistory", PlatformCoreDbContext.Schema))
                .Options);
        var role = db.Roles.FirstOrDefault(r => r.Code == code);
        return role?.Id ?? Guid.NewGuid();
    }

    private static (string UserName, string Email) UniqueIdentity(string prefix)
    {
        var suffix = Guid.NewGuid().ToString("N").Substring(0, 8);
        return ($"{prefix}_{suffix}", $"{prefix}_{suffix}@test.local");
    }

    [Fact]
    public async Task MD_004_CreateUser_WithRolesAndBranches()
    {
        // Act
        var (userName, email) = UniqueIdentity("alice");
        var userId = await _service.CreateUserAsync(
            userName, email, "hash", "Alice",
            new[] { CompanyAdminRoleId, BranchManagerRoleId },
            new[] { Guid.NewGuid(), Guid.NewGuid() });

        // Assert
        var user = await _db.Users.Include(u => u.UserRoles).ThenInclude(ur => ur.Role)
            .Include(u => u.BranchScopes)
            .FirstOrDefaultAsync(u => u.Id == userId);
        Assert.NotNull(user);
        Assert.StartsWith("alice_", user.UserName);
        Assert.True(user.IsActive);
        Assert.Equal(2, user.UserRoles.Count);
        Assert.Equal(2, user.BranchScopes.Count);
    }

    [Fact]
    public async Task MD_004_CreateUser_DuplicateUserName_Rejected()
    {
        // Arrange
        var (userName, email) = UniqueIdentity("bob");
        var userId = await _service.CreateUserAsync(
            userName, email, "hash", "Bob",
            new[] { CompanyAdminRoleId }, new List<Guid>());

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.CreateUserAsync(
                userName, "other@test.local", "hash", "Bob2",
                new[] { CompanyAdminRoleId }, new List<Guid>()));
    }

    [Fact]
    public async Task MD_004_AssignRoles_AddsAndRemoves()
    {
        // Arrange
        var (userName, email) = UniqueIdentity("carol");
        var userId = await _service.CreateUserAsync(
            userName, email, "hash", "Carol",
            new[] { CompanyAdminRoleId }, new List<Guid>());

        // Act - add BranchManager role
        await _service.AssignRolesAsync(userId, new[] { CompanyAdminRoleId, BranchManagerRoleId });

        // Assert
        var user = await _db.Users.Include(u => u.UserRoles)
            .FirstOrDefaultAsync(u => u.Id == userId);
        Assert.NotNull(user);
        Assert.Equal(2, user.UserRoles.Count);

        // Act - remove CompanyAdministrator role
        await _service.AssignRolesAsync(userId, new[] { BranchManagerRoleId });

        // Assert - only BranchManager remains
        user = await _db.Users.Include(u => u.UserRoles)
            .FirstOrDefaultAsync(u => u.Id == userId);
        Assert.NotNull(user);
        Assert.Single(user.UserRoles);
        Assert.Equal(BranchManagerRoleId, user.UserRoles.First().RoleId);
    }

    [Fact]
    public async Task MD_004_AssignBranches_AddsAndRemoves()
    {
        // Arrange
        var branchA = Guid.NewGuid();
        var branchB = Guid.NewGuid();
        var (userName, email) = UniqueIdentity("dave");
        var userId = await _service.CreateUserAsync(
            userName, email, "hash", "Dave",
            new[] { WarehouseManagerRoleId }, new[] { branchA });

        // Act - add branchB
        await _service.AssignBranchesAsync(userId, new[] { branchA, branchB });

        // Assert
        var user = await _db.Users.Include(u => u.BranchScopes)
            .FirstOrDefaultAsync(u => u.Id == userId);
        Assert.NotNull(user);
        Assert.Equal(2, user.BranchScopes.Count);

        // Act - remove branchA
        await _service.AssignBranchesAsync(userId, new[] { branchB });

        // Assert - only branchB remains
        user = await _db.Users.Include(u => u.BranchScopes)
            .FirstOrDefaultAsync(u => u.Id == userId);
        Assert.NotNull(user);
        Assert.Single(user.BranchScopes);
        Assert.Equal(branchB, user.BranchScopes.First().BranchId);
    }

    [Fact]
    public async Task MD_004_DeactivateUser_ActiveToInactive()
    {
        // Arrange
        var (userName, email) = UniqueIdentity("eve");
        var userId = await _service.CreateUserAsync(
            userName, email, "hash", "Eve",
            new[] { WarehouseManagerRoleId }, new List<Guid>());

        // Act
        await _service.DeactivateUserAsync(userId);

        // Assert
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId);
        Assert.NotNull(user);
        Assert.False(user.IsActive);
        Assert.NotNull(user.UpdatedAt);
    }

    [Fact]
    public async Task MD_004_ActivateUser_InactiveToActive()
    {
        // Arrange
        var (userName, email) = UniqueIdentity("frank");
        var userId = await _service.CreateUserAsync(
            userName, email, "hash", "Frank",
            new[] { WarehouseManagerRoleId }, new List<Guid>());
        await _service.DeactivateUserAsync(userId);

        // Act
        await _service.ActivateUserAsync(userId);

        // Assert
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId);
        Assert.NotNull(user);
        Assert.True(user.IsActive);
    }

    [Fact]
    public async Task BRN_009_LastActiveCompanyAdmin_CannotBeDeactivated()
    {
        // Arrange - single active Company Administrator
        var (userName, email) = UniqueIdentity("grace");
        var userId = await _service.CreateUserAsync(
            userName, email, "hash", "Grace",
            new[] { CompanyAdminRoleId }, new List<Guid>());

        // Act & Assert - last active Company Admin cannot be deactivated
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.DeactivateUserAsync(userId));

        // Assert - user remains active
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId);
        Assert.NotNull(user);
        Assert.True(user.IsActive);
    }

    [Fact]
    public async Task BRN_009_LastActiveCompanyAdmin_WithInactiveAdmin_StillBlocked()
    {
        // Arrange - one active Company Admin, one inactive Company Admin
        var (userName, email) = UniqueIdentity("heidi");
        var activeAdminId = await _service.CreateUserAsync(
            userName, email, "hash", "Heidi",
            new[] { CompanyAdminRoleId }, new List<Guid>());
        var (userName2, email2) = UniqueIdentity("ivan");
        var inactiveAdminId = await _service.CreateUserAsync(
            userName2, email2, "hash", "Ivan",
            new[] { CompanyAdminRoleId }, new List<Guid>());
        await _service.DeactivateUserAsync(inactiveAdminId);

        // Act & Assert - only one active Company Admin remains, cannot deactivate
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.DeactivateUserAsync(activeAdminId));
    }

    [Fact]
    public async Task BRN_009_LastActiveCompanyAdmin_WithAnotherActiveAdmin_CanBeDeactivated()
    {
        // Arrange - two active Company Administrators
        var (userName, email) = UniqueIdentity("judy");
        var admin1Id = await _service.CreateUserAsync(
            userName, email, "hash", "Judy",
            new[] { CompanyAdminRoleId }, new List<Guid>());
        var (userName2, email2) = UniqueIdentity("ken");
        var admin2Id = await _service.CreateUserAsync(
            userName2, email2, "hash", "Ken",
            new[] { CompanyAdminRoleId }, new List<Guid>());

        // Act - deactivating one is allowed when another active Company Admin exists
        await _service.DeactivateUserAsync(admin1Id);

        // Assert - admin1 is inactive, admin2 remains active
        var admin1 = await _db.Users.FirstOrDefaultAsync(u => u.Id == admin1Id);
        var admin2 = await _db.Users.FirstOrDefaultAsync(u => u.Id == admin2Id);
        Assert.NotNull(admin1);
        Assert.NotNull(admin2);
        Assert.False(admin1.IsActive);
        Assert.True(admin2.IsActive);
    }

    [Fact]
    public async Task BRN_009_NonAdminUser_CanAlwaysBeDeactivated()
    {
        // Arrange - non-admin user
        var (userName, email) = UniqueIdentity("leo");
        var userId = await _service.CreateUserAsync(
            userName, email, "hash", "Leo",
            new[] { WarehouseManagerRoleId }, new List<Guid>());

        // Act - non-admin can always be deactivated
        await _service.DeactivateUserAsync(userId);

        // Assert
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId);
        Assert.NotNull(user);
        Assert.False(user.IsActive);
    }

    [Fact]
    public async Task PLT_ROLE_3_BranchScopedCaller_CannotAssignForeignBranch()
    {
        // Arrange - system scope creates a user, then we switch to a branch-scoped
        // caller that cannot access the foreign branch
        var foreignBranch = Guid.NewGuid();
        var (userName, email) = UniqueIdentity("mallory");
        var userId = await _service.CreateUserAsync(
            userName, email, "hash", "Mallory",
            new[] { WarehouseManagerRoleId }, new List<Guid>());

        // Act & Assert - branch-scoped caller cannot assign foreign branch
        var holder = new BranchScopeHolder
        {
            Scope = new RequestBranchScope(new[] { Guid.NewGuid() }, isCompanyWide: false)
        };
        var scopedService = new UserService(_db, holder.Scope, _sessionFactory);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scopedService.AssignBranchesAsync(userId, new[] { foreignBranch }));
    }

    [Fact]
    public async Task PLT_ROLE_3_CompanyWideCaller_CanAssignAnyBranch()
    {
        // Arrange - company-wide caller can assign any branch
        var foreignBranch = Guid.NewGuid();
        var (userName, email) = UniqueIdentity("nancy");
        var userId = await _service.CreateUserAsync(
            userName, email, "hash", "Nancy",
            new[] { WarehouseManagerRoleId }, new List<Guid>());

        // Act - company-wide scope can assign any branch
        var holder = new BranchScopeHolder { Scope = SystemBranchScope.Create() };
        var companyWideService = new UserService(_db, holder.Scope, _sessionFactory);

        await companyWideService.AssignBranchesAsync(userId, new[] { foreignBranch });

        // Assert
        var user = await _db.Users.Include(u => u.BranchScopes)
            .FirstOrDefaultAsync(u => u.Id == userId);
        Assert.NotNull(user);
        Assert.Contains(user.BranchScopes, bs => bs.BranchId == foreignBranch);
    }

    [Fact]
    public async Task BRN_009_ConcurrentLastTwoAdmins_ExactlyOneDeactivated()
    {
        // Defect 6: two concurrent deactivations of the final two Company
        // Administrators must not both succeed. Exactly one is deactivated; the
        // loser gets the BRN-009 business error and at least one active admin remains.
        var (userName, email) = UniqueIdentity("cadminA");
        var adminAId = await _service.CreateUserAsync(
            userName, email, "hash", "CAdmin A",
            new[] { CompanyAdminRoleId }, new List<Guid>());
        var (userName2, email2) = UniqueIdentity("cadminB");
        var adminBId = await _service.CreateUserAsync(
            userName2, email2, "hash", "CAdmin B",
            new[] { CompanyAdminRoleId }, new List<Guid>());

        // Two independent services (own DbContext + session factory) race deactivation.
        await using var dbA = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        await using var dbB = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        var holder = new BranchScopeHolder { Scope = SystemBranchScope.Create() };
        var serviceA = new UserService(dbA, holder.Scope, new AmbientDbSessionFactory(dbA));
        var serviceB = new UserService(dbB, holder.Scope, new AmbientDbSessionFactory(dbB));

        async Task<(bool Success, Exception? Error)> TryDeactivateAsync(UserService svc, Guid id)
        {
            try
            {
                await svc.DeactivateUserAsync(id);
                return (true, null);
            }
            catch (Exception ex)
            {
                return (false, ex);
            }
        }

        var taskA = Task.Run(() => TryDeactivateAsync(serviceA, adminAId));
        var taskB = Task.Run(() => TryDeactivateAsync(serviceB, adminBId));
        var results = await Task.WhenAll(taskA, taskB);

        // Exactly one deactivation succeeds
        Assert.Equal(1, results.Count(r => r.Success));

        // The loser gets the established BRN-009 business error
        var failed = results.First(r => !r.Success);
        Assert.NotNull(failed.Error);
        Assert.Contains("BRN-009", failed.Error!.Message);

        // At least one active Company Administrator remains
        await using var dbCheck = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        var activeAdmins = await dbCheck.Users
            .Include(u => u.UserRoles)
            .ThenInclude(ur => ur.Role)
            .Where(u => u.IsActive)
            .ToListAsync();
        Assert.True(
            activeAdmins.Any(u => u.UserRoles.Any(ur => ur.Role.Code == SystemRoleCodes.CompanyAdministrator)),
            "At least one active Company Administrator must remain after concurrent deactivation.");
    }
}
