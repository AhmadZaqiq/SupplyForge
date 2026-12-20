using Microsoft.EntityFrameworkCore;
using SupplyForge.PlatformCore.Contracts.Security;

namespace SupplyForge.Fulfillment.Infrastructure.Data;

/// <summary>
/// Fulfillment module DbContext (ADR-001, ADR-003). Owns the <c>fulfillment</c>
/// schema: fulfillment orders/lines, packages and dispatches (A4). No other
/// module may read or write these tables (MOD-1) — cross-module access goes
/// through public contracts. Fulfillment never touches Inventory tables: pick
/// and dispatch stock effects go through <c>IReservationCommand</c> (MOD-2).
/// <para>
/// Branch ownership (BRN-010, Q-E): orders, packages and dispatches are
/// branch-owned via the selling <c>BranchId</c>. Writes outside the caller's
/// scope are rejected fail-closed; an EF global query filter hides out-of-scope
/// rows. System/company-wide scope sees all. Lines inherit their parent's
/// branch and carry no filter of their own (Sales pattern).
/// </para>
/// </summary>
public class FulfillmentDbContext : DbContext
{
    public const string Schema = "fulfillment";

    private readonly ICurrentBranchScope _branchScope;

    public FulfillmentDbContext(DbContextOptions<FulfillmentDbContext> options, ICurrentBranchScope branchScope)
        : base(options)
    {
        _branchScope = branchScope;
    }

    public DbSet<FulfillmentOrder> FulfillmentOrders => Set<FulfillmentOrder>();

    public DbSet<FulfillmentLine> FulfillmentLines => Set<FulfillmentLine>();

    public DbSet<Package> Packages => Set<Package>();

    public DbSet<PackageLine> PackageLines => Set<PackageLine>();

    public DbSet<Dispatch> Dispatches => Set<Dispatch>();

    public DbSet<DispatchLine> DispatchLines => Set<DispatchLine>();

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
    /// Rejects writes of branch-owned roots outside the caller's scope
    /// (BRN-010, Q-E fail closed). Lines inherit their parent's branch, so only
    /// the aggregate roots are checked.
    /// </summary>
    private void EnforceBranchScopeOnWrite()
    {
        var hasBranchOwned =
            ChangeTracker.Entries<FulfillmentOrder>().Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted) ||
            ChangeTracker.Entries<Package>().Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted) ||
            ChangeTracker.Entries<Dispatch>().Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted);
        if (!hasBranchOwned)
        {
            return;
        }

        // Q-E: fail closed — a write under no scope must not create branch data.
        if (_branchScope.IsSystem || _branchScope.IsCompanyWide)
        {
            return;
        }

        foreach (var entry in ChangeTracker.Entries<FulfillmentOrder>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified))
        {
            if (!_branchScope.CanAccess(entry.Entity.BranchId))
            {
                throw new InvalidOperationException(
                    "Branch scope rejected: creating or modifying a FulfillmentOrder outside the caller's scope (BRN-010).");
            }
        }

        foreach (var entry in ChangeTracker.Entries<Package>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified))
        {
            if (!_branchScope.CanAccess(entry.Entity.BranchId))
            {
                throw new InvalidOperationException(
                    "Branch scope rejected: creating or modifying a Package outside the caller's scope (BRN-010).");
            }
        }

        foreach (var entry in ChangeTracker.Entries<Dispatch>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified))
        {
            if (!_branchScope.CanAccess(entry.Entity.BranchId))
            {
                throw new InvalidOperationException(
                    "Branch scope rejected: creating or modifying a Dispatch outside the caller's scope (BRN-010).");
            }
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<FulfillmentOrder>(e =>
        {
            e.ToTable("FulfillmentOrder");
            e.HasKey(x => x.Id);
            // FUL-001: one fulfillment order per (Sales Order, warehouse).
            e.HasIndex(x => new { x.SalesOrderId, x.WarehouseId }).IsUnique();
            e.Property(x => x.Status).HasMaxLength(30).IsRequired(); // DM-5
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => new { x.BranchId, x.Status });
            e.HasIndex(x => x.RequestedDelivery); // FUL-003 priority/due ordering
            // Branch isolation (BRN-011…014, Q-E): system/company-wide see all;
            // no scope (fail closed) sees nothing.
            e.HasQueryFilter(x =>
                _branchScope.IsSystem ||
                _branchScope.IsCompanyWide ||
                (_branchScope.BranchIds.Count > 0 && _branchScope.BranchIds.Contains(x.BranchId)));
        });

        modelBuilder.Entity<FulfillmentLine>(e =>
        {
            e.ToTable("FulfillmentLine", t =>
            {
                t.HasCheckConstraint("CK_FulfillmentLine_QtyReserved_Positive", "[QtyReserved] > 0");
                t.HasCheckConstraint("CK_FulfillmentLine_QtyPicked_NonNegative", "[QtyPicked] >= 0");
                t.HasCheckConstraint("CK_FulfillmentLine_QtyShort_NonNegative", "[QtyShort] >= 0");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.QtyReserved).HasPrecision(18, 4);
            e.Property(x => x.QtyPicked).HasPrecision(18, 4);
            e.Property(x => x.QtyShort).HasPrecision(18, 4);
            e.Property(x => x.LocationCode).HasMaxLength(50).IsRequired();
            e.Property(x => x.ShortReason).HasMaxLength(500);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => new { x.FulfillmentOrderId, x.SalesOrderLineId }).IsUnique();
            e.HasIndex(x => x.SalesOrderLineId);
            e.HasOne(x => x.FulfillmentOrder)
                .WithMany(x => x.Lines)
                .HasForeignKey(x => x.FulfillmentOrderId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Package>(e =>
        {
            e.ToTable("Package");
            e.HasKey(x => x.Id);
            e.Property(x => x.Code).HasMaxLength(50).IsRequired();
            // FUL-021: a package id is unique per fulfillment order.
            e.HasIndex(x => new { x.FulfillmentOrderId, x.Code }).IsUnique();
            e.Property(x => x.WeightKg).HasPrecision(18, 3);
            e.Property(x => x.LengthCm).HasPrecision(18, 2);
            e.Property(x => x.WidthCm).HasPrecision(18, 2);
            e.Property(x => x.HeightCm).HasPrecision(18, 2);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => x.BranchId);
            e.HasQueryFilter(x =>
                _branchScope.IsSystem ||
                _branchScope.IsCompanyWide ||
                (_branchScope.BranchIds.Count > 0 && _branchScope.BranchIds.Contains(x.BranchId)));
            e.HasOne<FulfillmentOrder>()
                .WithMany()
                .HasForeignKey(x => x.FulfillmentOrderId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<PackageLine>(e =>
        {
            e.ToTable("PackageLine", t =>
                t.HasCheckConstraint("CK_PackageLine_Qty_Positive", "[Qty] > 0"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Qty).HasPrecision(18, 4);
            e.HasIndex(x => new { x.PackageId, x.SalesOrderLineId });
            e.HasOne(x => x.Package)
                .WithMany(x => x.Lines)
                .HasForeignKey(x => x.PackageId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Dispatch>(e =>
        {
            e.ToTable("Dispatch");
            e.HasKey(x => x.Id); // the DispatchId keyed by Finance (FUL-036)
            e.Property(x => x.TrackingNumber).HasMaxLength(100);
            e.Property(x => x.Status).HasMaxLength(30).IsRequired(); // FUL-035
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => x.BranchId);
            e.HasIndex(x => x.SalesOrderId);
            e.HasIndex(x => x.FulfillmentOrderId);
            e.HasQueryFilter(x =>
                _branchScope.IsSystem ||
                _branchScope.IsCompanyWide ||
                (_branchScope.BranchIds.Count > 0 && _branchScope.BranchIds.Contains(x.BranchId)));
            e.HasOne<FulfillmentOrder>()
                .WithMany()
                .HasForeignKey(x => x.FulfillmentOrderId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<DispatchLine>(e =>
        {
            e.ToTable("DispatchLine", t =>
                t.HasCheckConstraint("CK_DispatchLine_Qty_Positive", "[Qty] > 0"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Qty).HasPrecision(18, 4);
            e.HasIndex(x => new { x.DispatchId, x.SalesOrderLineId }).IsUnique();
            e.HasIndex(x => x.SalesOrderLineId);
            e.HasOne(x => x.Dispatch)
                .WithMany(x => x.Lines)
                .HasForeignKey(x => x.DispatchId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
