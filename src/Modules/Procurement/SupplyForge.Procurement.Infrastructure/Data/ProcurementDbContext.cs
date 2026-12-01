using Microsoft.EntityFrameworkCore;
using SupplyForge.PlatformCore.Contracts.Security;

namespace SupplyForge.Procurement.Infrastructure.Data;

/// <summary>
/// Procurement module DbContext (ADR-001, ADR-003). Owns the
/// <c>procurement</c> schema: purchase requisitions and their lines (A2-1b).
/// No other module may read or write these tables (MOD-1) — cross-module
/// access goes through this module's public contracts.
/// <para>
/// Branch ownership (BRN-010, Q-E): a requisition is branch-owned via
/// <c>BranchId</c> (derived from the destination warehouse). Writes outside
/// the caller's scope are rejected fail-closed; an EF global query filter
/// hides out-of-scope rows. System/company-wide scope sees all.
/// </para>
/// </summary>
public class ProcurementDbContext : DbContext
{
    public const string Schema = "procurement";

    private readonly ICurrentBranchScope _branchScope;

    public ProcurementDbContext(DbContextOptions<ProcurementDbContext> options, ICurrentBranchScope branchScope)
        : base(options)
    {
        _branchScope = branchScope;
    }

    public DbSet<PurchaseRequisition> PurchaseRequisitions => Set<PurchaseRequisition>();
    public DbSet<RequisitionLine> RequisitionLines => Set<RequisitionLine>();

    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        EnforceBranchScopeOnWrite();
        return base.SaveChangesAsync(cancellationToken);
    }

    public override int SaveChanges()
    {
        EnforceBranchScopeOnWrite();
        return base.SaveChanges();
    }

    /// <summary>
    /// Rejects writes of branch-owned requisitions outside the caller's scope
    /// (BRN-010, Q-E fail closed). Requisition lines inherit their parent's
    /// branch, so only the aggregate root is checked.
    /// </summary>
    private void EnforceBranchScopeOnWrite()
    {
        var hasBranchOwned = ChangeTracker.Entries<PurchaseRequisition>()
            .Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted);
        if (!hasBranchOwned)
        {
            return;
        }

        // Q-E: fail closed — a write under no scope must not create branch data.
        if (_branchScope.IsSystem || _branchScope.IsCompanyWide)
        {
            return;
        }

        foreach (var entry in ChangeTracker.Entries<PurchaseRequisition>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified))
        {
            if (!_branchScope.CanAccess(entry.Entity.BranchId))
            {
                throw new InvalidOperationException(
                    "Branch scope rejected: creating or modifying a PurchaseRequisition outside the caller's scope (BRN-010).");
            }
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<PurchaseRequisition>(e =>
        {
            e.ToTable("PurchaseRequisition");
            e.HasKey(x => x.Id);
            // Allocated on Submit (PLT-073a); a Draft has no number. The unique
            // index is filtered so multiple numberless Drafts coexist and a
            // deactivated number is never reused (PLT-073b, PLT-073c gaps allowed).
            e.Property(x => x.RequisitionNumber).HasMaxLength(50);
            e.HasIndex(x => x.RequisitionNumber).IsUnique().HasFilter("[RequisitionNumber] IS NOT NULL");
            e.Property(x => x.Status).HasMaxLength(30).IsRequired(); // DM-5
            e.Property(x => x.Justification).HasMaxLength(1000);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => new { x.BranchId, x.Status });
            // Branch isolation (BRN-011…014, Q-E): system/company-wide see all;
            // no scope (fail closed) sees nothing.
            e.HasQueryFilter(x =>
                _branchScope.IsSystem ||
                _branchScope.IsCompanyWide ||
                (_branchScope.BranchIds.Count > 0 && _branchScope.BranchIds.Contains(x.BranchId)));
        });

        modelBuilder.Entity<RequisitionLine>(e =>
        {
            e.ToTable("RequisitionLine", t =>
            {
                // DM-2 / PRC-001: a zero or negative quantity is meaningless.
                t.HasCheckConstraint("CK_RequisitionLine_Qty_Positive", "[Qty] > 0");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Qty).HasPrecision(18, 4); // DM-2 qty scale 4
            e.Property(x => x.Unit).HasMaxLength(20).IsRequired();
            e.HasOne<PurchaseRequisition>()
                .WithMany(x => x.Lines)
                .HasForeignKey(x => x.PurchaseRequisitionId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.PurchaseRequisitionId);
        });
    }
}