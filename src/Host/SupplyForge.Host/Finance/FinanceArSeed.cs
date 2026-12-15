using Microsoft.EntityFrameworkCore;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Domain;
using SupplyForge.PlatformCore.Infrastructure.Data;

namespace SupplyForge.Host.Finance;

/// <summary>
/// FIN-HTTP (B-12 Option B, 2026-12-15): Host-orchestrated idempotent seed of
/// the Finance AR permission codes and their Company Administrator mappings
/// into PlatformCoreDbContext. Mirrors ShippingSeed (Host composition root).
/// The payment/credit-note codes already existed in PermissionCodes but were
/// never catalogue-seeded; the two read codes are new (recorded in the
/// Decision Register). Company Administrator only — widen later by decision.
/// </summary>
public sealed class FinanceArSeed
{
    private const string ModuleName = "Finance";

    private static readonly (string Code, string Name)[] CataloguePermissions =
    [
        (PermissionCodes.FinanceCustomerInvoiceRead, "Read customer invoices"),
        (PermissionCodes.FinanceCustomerCreditNoteRead, "Read customer credit notes"),
        (PermissionCodes.FinancePaymentRecord, "Record customer payments"),
        (PermissionCodes.FinancePaymentAllocate, "Allocate customer payments"),
        (PermissionCodes.FinancePaymentCrossBranch, "Allocate customer payments cross-branch"),
        (PermissionCodes.FinanceCreditNoteCreate, "Create credit notes"),
        (PermissionCodes.FinanceCreditNoteApply, "Apply credit notes"),
        (PermissionCodes.FinanceCreditNoteVoid, "Void credit notes"),
    ];

    private readonly PlatformCoreDbContext _db;
    private readonly TimeProvider _clock;

    public FinanceArSeed(PlatformCoreDbContext db, TimeProvider clock)
    {
        _db = db;
        _clock = clock;
    }

    /// <summary>Idempotent get-or-insert; safe on every Host startup.</summary>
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
