using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SupplyForge.PlatformCore.Application.Email;
using SupplyForge.PlatformCore.Application.Security;
using SupplyForge.PlatformCore.Domain;
using SupplyForge.PlatformCore.Infrastructure.Data;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;

namespace SupplyForge.PlatformCore.Infrastructure.Application.Auth;

public sealed record RequestPasswordResetResult(bool Success);

public sealed record ResetPasswordResult(bool Success, string? Error);

/// <summary>
/// PLT-013 password reset: expiring single-use link; admin reset fallback (Q-5).
/// Email is optional in P1 (Q-5 / TD-2 / ADR-008): the link is sent via IEmailSender
/// (default Fake), and a manual/admin path exists. Revokes refresh tokens on reset
/// (PLT-011). Enumeration-safe: request always succeeds; the mail/token is only
/// produced for an active account.
/// </summary>
public sealed class PasswordResetService
{
    public static readonly TimeSpan ResetTokenLifetime = TimeSpan.FromMinutes(30);
    private const int MinPasswordLength = 8;

    private readonly PlatformCoreDbContext _db;
    private readonly IEmailSender _email;
    private readonly IAuditWriter _audit;
    private readonly TimeProvider _clock;
    private readonly IDbSessionFactory _sessionFactory;
    private readonly string _resetBaseUrl;

    public PasswordResetService(
        PlatformCoreDbContext db,
        IEmailSender email,
        IAuditWriter audit,
        TimeProvider clock,
        IDbSessionFactory sessionFactory,
        IConfiguration configuration)
    {
        _db = db;
        _email = email;
        _audit = audit;
        _clock = clock;
        _sessionFactory = sessionFactory;
        _resetBaseUrl = configuration["Auth:PasswordReset:BaseUrl"] ?? "http://localhost:5100";
    }

    public async Task<RequestPasswordResetResult> RequestAsync(string email, CancellationToken cancellationToken = default)
    {
        var normalized = email.Trim().ToLowerInvariant();
        var user = await _db.Users.FirstOrDefaultAsync(
            x => x.Email == normalized && x.IsActive, cancellationToken);

        // Enumeration-safe: always succeed; only materialize a link for an active account.
        if (user is null)
        {
            return new RequestPasswordResetResult(true);
        }

        var now = _clock.GetUtcNow();

        // Invalidate any outstanding tokens for this user before issuing a new one.
        var outstanding = await _db.PasswordResetTokens
            .Where(t => t.UserId == user.Id && t.UsedAt == null)
            .ToListAsync(cancellationToken);
        foreach (var stale in outstanding)
        {
            stale.UsedAt = now;
        }

        var (token, tokenHash) = OpaqueTokens.Create();
        _db.PasswordResetTokens.Add(new PasswordResetToken
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = tokenHash,
            ExpiresAt = now.Add(ResetTokenLifetime),
            CreatedAt = now,
        });

        var link = $"{_resetBaseUrl.TrimEnd('/')}/auth/password-reset/confirm?token={Uri.EscapeDataString(token)}";
        var minutes = (int)ResetTokenLifetime.TotalMinutes;
        await _email.SendAsync(
            user.Email,
            "Reset your password",
            $"Use this single-use link within {minutes} minutes to reset your password:\n{link}\n\nIf you did not request this, ignore this message.",
            cancellationToken);

        await _db.SaveChangesAsync(cancellationToken);
        await _audit.WriteAsync(
            "system", null, "user.password_reset_requested", "User", user.Id.ToString(), null, null, cancellationToken);

        return new RequestPasswordResetResult(true);
    }

    public async Task<ResetPasswordResult> ResetAsync(string token, string newPassword, CancellationToken cancellationToken = default)
    {
        if (!IsAcceptablePassword(newPassword))
        {
            return new ResetPasswordResult(false, "password_too_weak");
        }

        var tokenHash = OpaqueTokens.Hash(token);
        var now = _clock.GetUtcNow();

        await using var session = await _sessionFactory.BeginAsync(cancellationToken);
        var resetToken = await _db.PasswordResetTokens
            .Include(t => t.User)
            .SingleOrDefaultAsync(t => t.TokenHash == tokenHash, cancellationToken);

        if (resetToken is null || !resetToken.IsActive || resetToken.User is null || !resetToken.User.IsActive)
        {
            return new ResetPasswordResult(false, "invalid_or_expired");
        }

        resetToken.User.PasswordHash = PasswordHasher.Hash(newPassword);
        resetToken.UsedAt = now;

        // PLT-011: revoke all refresh tokens on password change.
        var refreshTokens = await _db.RefreshTokens
            .Where(t => t.UserId == resetToken.UserId && t.RevokedAt == null)
            .ToListAsync(cancellationToken);
        foreach (var rt in refreshTokens)
        {
            rt.RevokedAt = now;
        }

        await _db.SaveChangesAsync(cancellationToken);
        await _audit.WriteAsync(
            "system", null, "user.password_reset_completed", "User", resetToken.UserId.ToString(), null, null, cancellationToken);

        return new ResetPasswordResult(true, null);
    }

    public async Task<ResetPasswordResult> AdminResetAsync(
        Guid adminUserId, Guid targetUserId, string newPassword, CancellationToken cancellationToken = default)
    {
        if (!IsAcceptablePassword(newPassword))
        {
            return new ResetPasswordResult(false, "password_too_weak");
        }

        var now = _clock.GetUtcNow();
        var target = await _db.Users.FirstOrDefaultAsync(u => u.Id == targetUserId, cancellationToken);
        if (target is null)
        {
            return new ResetPasswordResult(false, "user_not_found");
        }

        target.PasswordHash = PasswordHasher.Hash(newPassword);

        var refreshTokens = await _db.RefreshTokens
            .Where(t => t.UserId == targetUserId && t.RevokedAt == null)
            .ToListAsync(cancellationToken);
        foreach (var rt in refreshTokens)
        {
            rt.RevokedAt = now;
        }

        await _db.SaveChangesAsync(cancellationToken);
        await _audit.WriteAsync(
            "user", adminUserId.ToString(), "user.password_reset_admin", "User", targetUserId.ToString(), null, null, cancellationToken);

        return new ResetPasswordResult(true, null);
    }

    private static bool IsAcceptablePassword(string password) =>
        !string.IsNullOrEmpty(password) && password.Length >= MinPasswordLength;
}