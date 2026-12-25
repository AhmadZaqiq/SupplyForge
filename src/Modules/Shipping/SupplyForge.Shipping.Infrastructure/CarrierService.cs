using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Shipping.Contracts;
using SupplyForge.Shipping.Domain;
using SupplyForge.Shipping.Infrastructure.Data;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;

namespace SupplyForge.Shipping.Infrastructure;

/// <summary>
/// Command service for the carrier master (SHP-001). A4 implements the carrier
/// master only; shipments/tracking/delivery (SHP-010…032) depend on Dispatch
/// (FUL-030…032), which consumes reservations (D-14), and are not implemented.
/// <para>
/// Carriers are company-wide (not branch-owned), so there is no branch guard.
/// Every command requires the <see cref="ShippingPermissionCodes.CarrierManage"/>
/// permission (PLT-020) and runs inside one ambient transaction (ADR-003,
/// MOD-TXN-01): the carrier mutation, the idempotency claim and the audit write
/// commit or roll back together. Create/Update/Deactivate are idempotent by
/// <paramref name="idempotencyKey"/> (IDEM-01…05): the carrier id is derived
/// deterministically from the key so a replay returns the same id without a
/// second insert (IDEM-03).
/// </para>
/// </summary>
public sealed class CarrierService
{
    private readonly ShippingDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IPermissionResolver _permissionResolver;
    private readonly IIdempotencyStore _idempotency;
    private readonly IAuditWriter _audit;
    private readonly IDbSessionFactory _sessionFactory;

    public CarrierService(
        ShippingDbContext db,
        ICurrentUser currentUser,
        IPermissionResolver permissionResolver,
        IIdempotencyStore idempotency,
        IAuditWriter audit,
        IDbSessionFactory sessionFactory)
    {
        _db = db;
        _currentUser = currentUser;
        _permissionResolver = permissionResolver;
        _idempotency = idempotency;
        _audit = audit;
        _sessionFactory = sessionFactory;
    }

    /// <summary>
    /// Creates an active manual carrier (SHP-001). Idempotent by
    /// <paramref name="idempotencyKey"/>.
    /// </summary>
    public async Task<Guid> CreateAsync(
        CreateCarrierCommand command,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        Validate(command);
        await RequireManagePermissionAsync(ct);

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("create", idempotencyKey);
        string hash = ComputeHash(command);
        Guid carrierId = DeriveId(key);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                bool exists = await _db.Carriers.AnyAsync(c => c.Id == carrierId, ct);
                if (!exists)
                {
                    throw new InvalidOperationException(
                        "Idempotency replay found no carrier for the completed key (IDEM-03).");
                }
                await session.CommitAsync(ct);
                return carrierId;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException(
                    "Idempotency payload mismatch on carrier create (IDEM-04).");

            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException(
                    "A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        // The unique code is checked AFTER the claim (so a replay short-circuits
        // above) and the claim is released if the code is taken, so a rejected
        // create never leaves an InProgress key behind (IDEM-05).
        if (await _db.Carriers.AnyAsync(c => c.Code == command.Code, ct))
        {
            await _idempotency.ReleaseAsync(key, ct);
            throw new InvalidOperationException(
                $"Carrier code '{command.Code}' already exists (SHP-001).");
        }

        var carrier = new Carrier
        {
            Id = carrierId,
            Name = command.Name.Trim(),
            Code = command.Code.Trim(),
            ServiceLevels = Normalize(command.ServiceLevels),
            ContactName = Normalize(command.ContactName),
            ContactPhone = Normalize(command.ContactPhone),
            ContactEmail = Normalize(command.ContactEmail),
            TrackingUrlPattern = Normalize(command.TrackingUrlPattern),
            IsActive = true,
            IntegrationType = CarrierIntegrationType.Manual,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

        _db.Carriers.Add(carrier);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            await session.RollbackAsync(ct);
            await _idempotency.ReleaseAsync(key, ct);
            throw new ConcurrencyConflictException(
                $"Carrier {carrier.Id} was modified concurrently; rejected (concurrency conflict).", ex);
        }

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "CarrierCreated",
            entityType: "Carrier",
            entityId: carrier.Id.ToString(),
            branchId: null,
            detailsJson: null,
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
        return carrier.Id;
    }

    /// <summary>
    /// Updates a carrier's editable fields (SHP-001). The code is immutable once
    /// created (it is the carrier's stable business key). Idempotent by
    /// <paramref name="idempotencyKey"/>; the RowVersion is advanced as an
    /// optimistic-concurrency backstop.
    /// </summary>
    public async Task UpdateAsync(
        Guid carrierId,
        UpdateCarrierCommand command,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        ValidateEditable(command);
        await RequireManagePermissionAsync(ct);

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey($"update:{carrierId}", idempotencyKey);
        string hash = ComputeEditableHash(command);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException(
                    "Idempotency payload mismatch on carrier update (IDEM-04).");

            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException(
                    "A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        Carrier? carrier = await _db.Carriers.FirstOrDefaultAsync(c => c.Id == carrierId, ct);
        if (carrier is null)
        {
            throw new InvalidOperationException("Carrier not found (SHP-001).");
        }

        carrier.Name = command.Name.Trim();
        carrier.ServiceLevels = Normalize(command.ServiceLevels);
        carrier.ContactName = Normalize(command.ContactName);
        carrier.ContactPhone = Normalize(command.ContactPhone);
        carrier.ContactEmail = Normalize(command.ContactEmail);
        carrier.TrackingUrlPattern = Normalize(command.TrackingUrlPattern);
        carrier.IsActive = command.IsActive;
        carrier.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            await session.RollbackAsync(ct);
            await _idempotency.ReleaseAsync(key, ct);
            throw new ConcurrencyConflictException(
                $"Carrier {carrierId} was modified concurrently; rejected (concurrency conflict).", ex);
        }

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "CarrierUpdated",
            entityType: "Carrier",
            entityId: carrier.Id.ToString(),
            branchId: null,
            detailsJson: null,
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    private async Task RequireManagePermissionAsync(CancellationToken ct)
    {
        bool granted = await _permissionResolver.HasPermissionAsync(
            _currentUser.UserId ?? Guid.Empty, ShippingPermissionCodes.CarrierManage, ct);
        if (!granted)
        {
            throw new InvalidOperationException(
                $"Missing permission {ShippingPermissionCodes.CarrierManage} (SHP-001).");
        }
    }

    private static void Validate(CreateCarrierCommand command)
    {
        if (string.IsNullOrWhiteSpace(command.Name))
        {
            throw new ArgumentException("Carrier name is required (SHP-001).", nameof(command));
        }
        if (string.IsNullOrWhiteSpace(command.Code))
        {
            throw new ArgumentException("Carrier code is required (SHP-001).", nameof(command));
        }
    }

    private static void ValidateEditable(UpdateCarrierCommand command)
    {
        if (string.IsNullOrWhiteSpace(command.Name))
        {
            throw new ArgumentException("Carrier name is required (SHP-001).", nameof(command));
        }
    }

    private static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private string BuildKey(string commandType, string idempotencyKey)
    {
        string userId = _currentUser.UserId?.ToString() ?? "anonymous";
        return $"carrier:{commandType}:{userId}:{idempotencyKey}";
    }

    /// <summary>
    /// Derives a stable carrier id from the idempotency key so a replay returns
    /// the same id without a second insert (IDEM-03).
    /// </summary>
    private static Guid DeriveId(string key)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return new Guid(hash.AsSpan(0, 16));
    }

    private static string ComputeHash(CreateCarrierCommand command)
    {
        var sb = new StringBuilder();
        sb.Append(command.Name).Append('|');
        sb.Append(command.Code).Append('|');
        sb.Append(command.ServiceLevels).Append('|');
        sb.Append(command.ContactName).Append('|');
        sb.Append(command.ContactPhone).Append('|');
        sb.Append(command.ContactEmail).Append('|');
        sb.Append(command.TrackingUrlPattern).Append('|');
        return Hash(sb.ToString());
    }

    private static string ComputeEditableHash(UpdateCarrierCommand command)
    {
        var sb = new StringBuilder();
        sb.Append(command.Name).Append('|');
        sb.Append(command.ServiceLevels).Append('|');
        sb.Append(command.ContactName).Append('|');
        sb.Append(command.ContactPhone).Append('|');
        sb.Append(command.ContactEmail).Append('|');
        sb.Append(command.TrackingUrlPattern).Append('|');
        sb.Append(command.IsActive);
        return Hash(sb.ToString());
    }

    private static string Hash(string input)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(input);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}

/// <summary>
/// Command to create a carrier (SHP-001). Integration type is Manual in P1.
/// </summary>
public sealed record CreateCarrierCommand(
    string Name,
    string Code,
    string? ServiceLevels,
    string? ContactName,
    string? ContactPhone,
    string? ContactEmail,
    string? TrackingUrlPattern);

/// <summary>
/// Command to update a carrier's editable fields (SHP-001). The code is
/// immutable; <see cref="IsActive"/> toggles the active flag.
/// </summary>
public sealed record UpdateCarrierCommand(
    string Name,
    string? ServiceLevels,
    string? ContactName,
    string? ContactPhone,
    string? ContactEmail,
    string? TrackingUrlPattern,
    bool IsActive);