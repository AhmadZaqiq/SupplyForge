using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SupplyForge.PlatformCore.Application.Email;
using SupplyForge.PlatformCore.Application.Security;
using SupplyForge.PlatformCore.Domain;
using SupplyForge.PlatformCore.Infrastructure.Application.Auth;
using SupplyForge.PlatformCore.Infrastructure.Data;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;

namespace SupplyForge.PlatformCore.IntegrationTests;

/// <summary>
/// PLT-013 password reset (expiring single-use link + admin fallback; email
/// optional per Q-5/TD-2/ADR-008) on a real SQL Server throwaway database.
/// Exercises PasswordResetService directly (the HTTP wrappers are thin and
/// covered by build/route tests). The ambient multi-module transaction atomicity
/// is covered by AmbientTransactionTests; here the single-DbContext SaveChanges
/// is the atomic unit, which is what the reset logic depends on.
/// Requirement ID is in every test name (NFR-051).
/// </summary>
public sealed class PasswordResetTests : IAsyncLifetime
{
    private string _dbName = string.Empty;
    private PlatformCoreDbContext _db = null!;
    private FakeEmailSender _email = null!;
    private PasswordResetService _reset = null!;
    private readonly List<string> _audit = new();

    public async Task InitializeAsync()
    {
        try
        {
            _dbName = ThrowawayDatabase.NewName("PlatReset");
            await ThrowawayDatabase.CreateAsync(_dbName);
            _db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
            await _db.Database.MigrateAsync();
            Assert.False(_db.Database.HasPendingModelChanges());

            _email = new FakeEmailSender(new EmailOptions());
            _reset = new PasswordResetService(
                _db,
                _email,
                new RecordingAudit(_audit),
                TimeProvider.System,
                new NoopSessionFactory(),
                new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Auth:PasswordReset:BaseUrl"] = "http://localhost/test",
                    })
                    .Build());
        }
        catch
        {
            await ThrowawayDatabase.CleanupAfterFailedInitializeAsync(_dbName);
            throw;
        }
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await ThrowawayDatabase.DropAsync(_dbName);
    }

    private async Task<Guid> CreateUserAsync(string userName, string password)
    {
        var user = new User
        {
            Id = Guid.NewGuid(),
            UserName = userName,
            Email = $"{userName}@test.local",
            PasswordHash = PasswordHasher.Hash(password),
            DisplayName = userName,
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        _db.Users.Add(user);
        await _db.SaveChangesAsync();
        return user.Id;
    }

    private static async Task AddRefreshTokenAsync(PlatformCoreDbContext db, Guid userId)
    {
        db.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TokenHash = $"hash-{Guid.NewGuid():N}",
            FamilyId = Guid.NewGuid(),
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private static string ExtractToken(string emailBody)
    {
        const string marker = "token=";
        var idx = emailBody.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(idx >= 0, "reset link with token not found in email body");
        var start = idx + marker.Length;
        var end = start;
        while (end < emailBody.Length && !char.IsWhiteSpace(emailBody[end]))
        {
            end++;
        }
        return Uri.UnescapeDataString(emailBody[start..end]);
    }

    [Fact]
    public async Task PLT_013_RequestSendsSingleUseLink_ResetChangesPassword_RevokesRefreshTokens_ReuseRejected()
    {
        var userId = await CreateUserAsync("resetuser", "OldPass123!");
        await AddRefreshTokenAsync(_db, userId);

        var req = await _reset.RequestAsync("resetuser@test.local");
        Assert.True(req.Success);

        var sent = Assert.Single(_email.Sent);
        Assert.Equal("resetuser@test.local", sent.To);
        Assert.Contains("Reset your password", sent.Subject);
        var token = ExtractToken(sent.Body);

        var reset = await _reset.ResetAsync(token, "NewPass456!");
        Assert.True(reset.Success);

        var user = await _db.Users.SingleAsync(u => u.Id == userId);
        Assert.True(PasswordHasher.Verify("NewPass456!", user.PasswordHash));
        Assert.False(PasswordHasher.Verify("OldPass123!", user.PasswordHash));

        // PLT-011: all refresh tokens revoked on password change.
        var rt = await _db.RefreshTokens.SingleAsync(t => t.UserId == userId);
        Assert.NotNull(rt.RevokedAt);

        // Single-use: reusing the same token is rejected.
        var reuse = await _reset.ResetAsync(token, "Another789!");
        Assert.False(reuse.Success);
        Assert.Equal("invalid_or_expired", reuse.Error);
    }

    [Fact]
    public async Task PLT_013_ExpiredToken_Rejected()
    {
        await CreateUserAsync("expireduser", "OldPass123!");
        await _reset.RequestAsync("expireduser@test.local");
        var token = ExtractToken(_email.Sent.Last().Body);

        var hash = OpaqueTokens.Hash(token);
        var row = await _db.PasswordResetTokens.SingleAsync(t => t.TokenHash == hash);
        row.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await _db.SaveChangesAsync();

        var reset = await _reset.ResetAsync(token, "NewPass456!");
        Assert.False(reset.Success);
        Assert.Equal("invalid_or_expired", reset.Error);
    }

    [Fact]
    public async Task PLT_013_AdminResetFallback_ChangesPassword_RevokesRefreshTokens()
    {
        var adminId = await CreateUserAsync("adminuser", "AdminPass123!");
        var targetId = await CreateUserAsync("targetuser", "TargetPass123!");
        await AddRefreshTokenAsync(_db, targetId);

        var result = await _reset.AdminResetAsync(adminId, targetId, "BrandNew999!");
        Assert.True(result.Success);

        var target = await _db.Users.SingleAsync(u => u.Id == targetId);
        Assert.True(PasswordHasher.Verify("BrandNew999!", target.PasswordHash));
        Assert.False(PasswordHasher.Verify("TargetPass123!", target.PasswordHash));

        var rt = await _db.RefreshTokens.SingleAsync(t => t.UserId == targetId);
        Assert.NotNull(rt.RevokedAt);
    }

    [Fact]
    public async Task PLT_013_WeakPassword_Rejected_PasswordUnchanged()
    {
        await CreateUserAsync("weakuser", "OldPass123!");
        await _reset.RequestAsync("weakuser@test.local");
        var token = ExtractToken(_email.Sent.Last().Body);

        var result = await _reset.ResetAsync(token, "short");
        Assert.False(result.Success);
        Assert.Equal("password_too_weak", result.Error);

        var user = await _db.Users.SingleAsync(u => u.UserName == "weakuser");
        Assert.True(PasswordHasher.Verify("OldPass123!", user.PasswordHash));
    }

    [Fact]
    public async Task PLT_013_Request_NonexistentOrInactive_EnumerationSafe_NoEmail()
    {
        await CreateUserAsync("realuser", "OldPass123!");
        // Deactivate a second user.
        var inactive = await _db.Users.SingleAsync(u => u.UserName == "realuser");
        inactive.IsActive = false;
        await _db.SaveChangesAsync();

        // Neither an unknown email nor an inactive account should emit a reset link.
        await _reset.RequestAsync("ghost@test.local");
        await _reset.RequestAsync("realuser@test.local");
        Assert.Empty(_email.Sent);
    }

    private sealed class NoopSessionFactory : IDbSessionFactory
    {
        public Task<IDbSession> BeginAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IDbSession>(new NoopSession());

        private sealed class NoopSession : IDbSession
        {
            public bool IsCompleted => false;
            public Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task RollbackAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingAudit : IAuditWriter
    {
        private readonly List<string> _log;
        public RecordingAudit(List<string> log) => _log = log;

        public Task WriteAsync(
            string actorType,
            string? actorId,
            string action,
            string? entityType,
            string? entityId,
            string? branchId,
            string? detailsJson,
            CancellationToken cancellationToken = default)
        {
            _log.Add($"{actorType}:{action}:{entityId}");
            return Task.CompletedTask;
        }
    }
}