using Microsoft.EntityFrameworkCore;
using SupplyForge.PlatformCore.Domain;
using SupplyForge.PlatformCore.Infrastructure.Data;
using SupplyForge.Shipping.Contracts;

namespace SupplyForge.Host.Shipping;

/// <summary>
/// SHIP-1 INC3: Host-orchestrated idempotent seed of the Shipping module
/// permission codes and their role mappings into PlatformCoreDbContext.
/// Mirrors FulfillmentSeed/IntegrationsSeed (Host composition root; the
/// module does not reference PlatformCore.Infrastructure). All three codes —
/// including the previously unseeded <c>shipping.carrier.manage</c> — are
/// granted to Company Administrator only: the most-restrictive agent default
/// (TD-11 pattern, owner review).
/// </summary>
public sealed class ShippingSeed
{
    private const string ModuleName = "Shipping";

    private static readonly (string Code, string Name)[] CataloguePermissions =
    [
        (ShippingPermissionCodes.CarrierManage, "Manage carriers"),
        (ShippingPermissionCodes.ShipmentRead, "Read shipments"),
        (ShippingPermissionCodes.ShipmentManage, "Manage shipments"),
    ];

    private readonly PlatformCoreDbContext _db;
    private readonly TimeProvider _clock;

    public ShippingSeed(PlatformCoreDbContext db, TimeProvider clock)
    {
        _db = db;
        _clock = clock;
    }

    /// <summary>
    /// Creates any missing Shipping permission rows and the
    /// Company Administrator → all-codes role mappings. Idempotent: safe to
    /// run on every Host startup; a concurrent restart that loses the insert
    /// race re-queries the winner's committed row instead of failing.
    /// </summary>
    public async Task EnsureSeededAsync(CancellationToken cancellationToken = default)
    {
        foreach (var permission in CataloguePermissions)
        {
            await EnsurePermissionAsync(permission.Code, permission.Name, cancellationToken);
        }

        await EnsureRoleAsync(SystemRoleCodes.CompanyAdministrator, "Company Administrator", cancellationToken);

        foreach (var permission in CataloguePermissions)
        {
            await EnsureRolePermissionAsync(
                SystemRoleCodes.CompanyAdministrator,
                permission.Code,
                cancellationToken);
        }
    }

    private async Task EnsurePermissionAsync(string code, string name, CancellationToken cancellationToken)
    {
        if (!await _db.Permissions.AnyAsync(p => p.Code == code, cancellationToken))
        {
            _db.Permissions.Add(new Permission
            {
                Id = Guid.NewGuid(),
                Code = code,
                Name = name,
                Module = ModuleName,
            });

            try
            {
                await _db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex)
            {
                _db.ChangeTracker.Clear();
                if (!await _db.Permissions.AnyAsync(p => p.Code == code, cancellationToken))
                {
                    throw new InvalidOperationException($"Permission seed failed for '{code}'.", ex);
                }
            }
        }

        await _db.Permissions
            .Where(p => p.Code == code && p.Module == null)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Module, ModuleName), cancellationToken);
    }

    private async Task EnsureRoleAsync(string code, string name, CancellationToken cancellationToken)
    {
        if (await _db.Roles.AnyAsync(r => r.Code == code, cancellationToken))
        {
            return;
        }

        _db.Roles.Add(new Role
        {
            Id = Guid.NewGuid(),
            Code = code,
            Name = name,
            IsSystem = true,
            CreatedAt = _clock.GetUtcNow(),
        });

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            _db.ChangeTracker.Clear();
            if (!await _db.Roles.AnyAsync(r => r.Code == code, cancellationToken))
            {
                throw new InvalidOperationException($"Role seed failed for '{code}'.", ex);
            }
        }
    }

    private async Task EnsureRolePermissionAsync(
        string roleCode,
        string permissionCode,
        CancellationToken cancellationToken)
    {
        var role = await _db.Roles.FirstAsync(r => r.Code == roleCode, cancellationToken);
        var permission = await _db.Permissions.FirstAsync(p => p.Code == permissionCode, cancellationToken);

        var linked = await _db.RolePermissions
            .AnyAsync(rp => rp.RoleId == role.Id && rp.PermissionId == permission.Id, cancellationToken);
        if (linked)
        {
            return;
        }

        _db.RolePermissions.Add(new RolePermission { RoleId = role.Id, PermissionId = permission.Id });

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            _db.ChangeTracker.Clear();
            if (!await _db.RolePermissions
                    .AnyAsync(rp => rp.RoleId == role.Id && rp.PermissionId == permission.Id, cancellationToken))
            {
                throw new InvalidOperationException(
                    $"Role bundle seed failed for '{roleCode}' -> '{permissionCode}'.", ex);
            }
        }
    }
}
