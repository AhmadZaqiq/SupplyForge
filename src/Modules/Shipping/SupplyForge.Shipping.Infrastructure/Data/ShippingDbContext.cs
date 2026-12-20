using Microsoft.EntityFrameworkCore;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Shipping.Domain;

namespace SupplyForge.Shipping.Infrastructure.Data;

/// <summary>
/// Shipping module DbContext (ADR-001, ADR-003). Owns the <c>shipping</c>
/// schema: the carrier master (SHP-001, company-wide), shipments and lines
/// (SHP-010), tracking events (SHP-020) and the carrier status mapping table
/// (SHP-022, company-wide). No other module may read or write these tables
/// (MOD-1) — cross-module access goes through public contracts.
/// <para>
/// Branch ownership (BRN-010, Q-E): shipments and tracking events are
/// branch-owned via <c>BranchId</c>. Writes outside the caller's scope are
/// rejected fail-closed; an EF global query filter hides out-of-scope rows.
/// Lines inherit their parent shipment's branch and carry no filter of their
/// own (Sales pattern). Carriers and status mappings are company-wide master
/// data and carry no filter.
/// </para>
/// </summary>
public class ShippingDbContext : DbContext
{
    public const string Schema = "shipping";

    private readonly ICurrentBranchScope _branchScope;

    public ShippingDbContext(DbContextOptions<ShippingDbContext> options, ICurrentBranchScope branchScope)
        : base(options)
    {
        _branchScope = branchScope;
    }

    public DbSet<Carrier> Carriers => Set<Carrier>();

    public DbSet<Shipment> Shipments => Set<Shipment>();

    public DbSet<ShipmentLine> ShipmentLines => Set<ShipmentLine>();

    public DbSet<TrackingEvent> TrackingEvents => Set<TrackingEvent>();

    public DbSet<CarrierStatusMapping> CarrierStatusMappings => Set<CarrierStatusMapping>();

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
            ChangeTracker.Entries<Shipment>().Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted) ||
            ChangeTracker.Entries<TrackingEvent>().Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted);
        if (!hasBranchOwned)
        {
            return;
        }

        // Q-E: fail closed — a write under no scope must not create branch data.
        if (_branchScope.IsSystem || _branchScope.IsCompanyWide)
        {
            return;
        }

        foreach (var entry in ChangeTracker.Entries<Shipment>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified))
        {
            if (!_branchScope.CanAccess(entry.Entity.BranchId))
            {
                throw new InvalidOperationException(
                    "Branch scope rejected: creating or modifying a Shipment outside the caller's scope (BRN-010).");
            }
        }

        foreach (var entry in ChangeTracker.Entries<TrackingEvent>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified))
        {
            if (!_branchScope.CanAccess(entry.Entity.BranchId))
            {
                throw new InvalidOperationException(
                    "Branch scope rejected: creating or modifying a TrackingEvent outside the caller's scope (BRN-010).");
            }
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<Carrier>(e =>
        {
            e.ToTable("Carrier");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.Code).HasMaxLength(50).IsRequired();
            // SHP-001: a carrier code is unique per company.
            e.HasIndex(x => x.Code).IsUnique();
            e.Property(x => x.ServiceLevels).HasMaxLength(500);
            e.Property(x => x.ContactName).HasMaxLength(200);
            e.Property(x => x.ContactPhone).HasMaxLength(50);
            e.Property(x => x.ContactEmail).HasMaxLength(200);
            e.Property(x => x.TrackingUrlPattern).HasMaxLength(500);
            e.Property(x => x.IntegrationType).HasConversion<int>().IsRequired();
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => x.IsActive);
        });

        modelBuilder.Entity<Shipment>(e =>
        {
            e.ToTable("Shipment");
            e.HasKey(x => x.Id);
            // SHP-010/ADR-003: exactly one shipment per DispatchId.
            e.HasIndex(x => x.DispatchId).IsUnique();
            e.Property(x => x.TrackingNumber).HasMaxLength(100);
            e.Property(x => x.Status).HasConversion<int>().IsRequired();
            e.Property(x => x.EstimatedCost).HasPrecision(18, 2); // SHP-013, TD-1 scale 2
            e.Property(x => x.ActualCost).HasPrecision(18, 2);
            e.Property(x => x.DeliveryProofName).HasMaxLength(200);
            e.Property(x => x.DeliveryProofReference).HasMaxLength(200);
            e.Property(x => x.DeliveryFailureReason).HasMaxLength(500);
            e.Property(x => x.ExceptionReason).HasMaxLength(500);
            e.Property(x => x.CancelReason).HasMaxLength(500);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => x.BranchId);
            e.HasIndex(x => x.SalesOrderId);
            e.HasIndex(x => x.CarrierId);
            // Branch isolation (BRN-011…014, Q-E): system/company-wide see all;
            // no scope (fail closed) sees nothing.
            e.HasQueryFilter(x =>
                _branchScope.IsSystem ||
                _branchScope.IsCompanyWide ||
                (_branchScope.BranchIds.Count > 0 && _branchScope.BranchIds.Contains(x.BranchId)));
        });

        modelBuilder.Entity<ShipmentLine>(e =>
        {
            e.ToTable("ShipmentLine", t =>
                t.HasCheckConstraint("CK_ShipmentLine_Qty_Positive", "[Qty] > 0"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Qty).HasPrecision(18, 4);
            e.HasIndex(x => new { x.ShipmentId, x.SalesOrderLineId });
            e.HasOne(x => x.Shipment)
                .WithMany(x => x.Lines)
                .HasForeignKey(x => x.ShipmentId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<TrackingEvent>(e =>
        {
            e.ToTable("TrackingEvent");
            e.HasKey(x => x.Id);
            e.Property(x => x.Location).HasMaxLength(200);
            e.Property(x => x.CarrierCode).HasMaxLength(50).IsRequired();
            e.Property(x => x.CarrierStatusCode).HasMaxLength(100).IsRequired();
            e.Property(x => x.MappedStatus).HasConversion<int>().IsRequired();
            // SHP-021: the same carrier event delivered twice is one row.
            e.HasIndex(x => new { x.ShipmentId, x.OccurredAt, x.CarrierCode, x.CarrierStatusCode }).IsUnique();
            e.HasIndex(x => x.BranchId);
            e.HasQueryFilter(x =>
                _branchScope.IsSystem ||
                _branchScope.IsCompanyWide ||
                (_branchScope.BranchIds.Count > 0 && _branchScope.BranchIds.Contains(x.BranchId)));
            e.HasOne<Shipment>()
                .WithMany()
                .HasForeignKey(x => x.ShipmentId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CarrierStatusMapping>(e =>
        {
            e.ToTable("CarrierStatusMapping");
            e.HasKey(x => x.Id);
            e.Property(x => x.CarrierCode).HasMaxLength(50).IsRequired();
            e.Property(x => x.CarrierStatusCode).HasMaxLength(100).IsRequired();
            e.Property(x => x.CommonStatus).HasConversion<int>().IsRequired();
            // SHP-022: one common status per (carrier, carrier status).
            e.HasIndex(x => new { x.CarrierCode, x.CarrierStatusCode }).IsUnique();
        });
    }
}
