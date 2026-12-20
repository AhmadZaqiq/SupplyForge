using Microsoft.EntityFrameworkCore;
using SupplyForge.PlatformCore.Contracts.Security;

namespace SupplyForge.Sales.Infrastructure.Data;

/// <summary>
/// Sales module DbContext (ADR-001, ADR-003). Owns the <c>sales</c> schema:
/// sales orders and their lines (A3). No other module may read or write these
/// tables (MOD-1) — cross-module access goes through this module's public
/// contracts.
/// <para>
/// Branch ownership (BRN-010, Q-E): an order is branch-owned via the selling
/// <c>BranchId</c>. Writes outside the caller's scope are rejected fail-closed;
/// an EF global query filter hides out-of-scope rows. System/company-wide scope
/// sees all.
/// </para>
/// </summary>
public class SalesDbContext : DbContext
{
    public const string Schema = "sales";

    private readonly ICurrentBranchScope _branchScope;

    public SalesDbContext(DbContextOptions<SalesDbContext> options, ICurrentBranchScope branchScope)
        : base(options)
    {
        _branchScope = branchScope;
    }

    public DbSet<SalesOrder> SalesOrders => Set<SalesOrder>();
    public DbSet<SalesOrderLine> SalesOrderLines => Set<SalesOrderLine>();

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
    /// Rejects writes of branch-owned orders outside the caller's scope
    /// (BRN-010, Q-E fail closed). Lines inherit their parent's branch, so only
    /// the aggregate root is checked.
    /// </summary>
    private void EnforceBranchScopeOnWrite()
    {
        var hasBranchOwned = ChangeTracker.Entries<SalesOrder>()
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

        foreach (var entry in ChangeTracker.Entries<SalesOrder>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified))
        {
            if (!_branchScope.CanAccess(entry.Entity.BranchId))
            {
                throw new InvalidOperationException(
                    "Branch scope rejected: creating or modifying a SalesOrder outside the caller's scope (BRN-010).");
            }
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<SalesOrder>(e =>
        {
            e.ToTable("SalesOrder");
            e.HasKey(x => x.Id);
            // Allocated on Confirm (PLT-073a); a Draft has no number. The unique
            // index is filtered so multiple numberless Drafts coexist and a
            // deactivated number is never reused (PLT-073b, PLT-073c gaps allowed).
            e.Property(x => x.OrderNumber).HasMaxLength(50);
            e.HasIndex(x => x.OrderNumber).IsUnique().HasFilter("[OrderNumber] IS NOT NULL");
            e.Property(x => x.Status).HasMaxLength(30).IsRequired(); // DM-5
            e.Property(x => x.Terms).HasMaxLength(1000);
            e.Property(x => x.Notes).HasMaxLength(1000);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => new { x.BranchId, x.Status });
            // FIFO by confirmation time (SAL-041); ConfirmedAt is null for Drafts.
            e.HasIndex(x => x.ConfirmedAt);
            // Branch isolation (BRN-011…014, Q-E): system/company-wide see all;
            // no scope (fail closed) sees nothing.
            e.HasQueryFilter(x =>
                _branchScope.IsSystem ||
                _branchScope.IsCompanyWide ||
                (_branchScope.BranchIds.Count > 0 && _branchScope.BranchIds.Contains(x.BranchId)));
        });

        modelBuilder.Entity<SalesOrderLine>(e =>
        {
            e.ToTable("SalesOrderLine", t =>
            {
                // DM-2 / SAL-030: a zero or negative quantity is meaningless.
                t.HasCheckConstraint("CK_SalesOrderLine_Qty_Positive", "[Qty] > 0");
                t.HasCheckConstraint("CK_SalesOrderLine_Discount_NonNegative", "[Discount] >= 0");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Qty).HasPrecision(18, 4); // DM-2 qty scale 4
            e.Property(x => x.UnitPrice).HasPrecision(18, 4);
            e.Property(x => x.Discount).HasPrecision(18, 4);
            e.Property(x => x.TaxRate).HasPrecision(18, 6); // FIN-CALC-10 ~6 dp
            e.Property(x => x.NetAmount).HasPrecision(18, 2); // A-1 money scale 2
            e.Property(x => x.TaxAmount).HasPrecision(18, 2);
            e.Property(x => x.TotalAmount).HasPrecision(18, 2);
            e.Property(x => x.Unit).HasMaxLength(20).IsRequired();
            e.HasOne<SalesOrder>()
                .WithMany(x => x.Lines)
                .HasForeignKey(x => x.SalesOrderId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.SalesOrderId);
        });
    }
}