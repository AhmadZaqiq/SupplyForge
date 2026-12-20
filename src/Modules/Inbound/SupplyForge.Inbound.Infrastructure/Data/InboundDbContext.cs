using Microsoft.EntityFrameworkCore;
using SupplyForge.Inbound.Domain;
using SupplyForge.PlatformCore.Contracts.Security;

namespace SupplyForge.Inbound.Infrastructure.Data;

/// <summary>
/// Inbound module DbContext (ADR-001, ADR-003). Owns the
/// <c>inbound</c> schema: expected deliveries and their lines (A2-2).
/// No other module may read or write these tables (MOD-1) — cross-module
/// access goes through this module's public contracts.
/// <para>
/// Branch ownership (BRN-010, Q-E): an expected delivery is branch-owned via
/// <c>BranchId</c> (derived from the warehouse). Writes outside the caller's
/// scope are rejected fail-closed; an EF global query filter hides
/// out-of-scope rows. System/company-wide scope sees all.
/// </para>
/// </summary>
public class InboundDbContext : DbContext
{
    public const string Schema = "inbound";

    private readonly ICurrentBranchScope _branchScope;

    public InboundDbContext(DbContextOptions<InboundDbContext> options, ICurrentBranchScope branchScope)
        : base(options)
    {
        _branchScope = branchScope;
    }

    public DbSet<ExpectedDelivery> ExpectedDeliveries => Set<ExpectedDelivery>();
    public DbSet<ExpectedDeliveryLine> ExpectedDeliveryLines => Set<ExpectedDeliveryLine>();
    public DbSet<GoodsReceipt> GoodsReceipts => Set<GoodsReceipt>();
    public DbSet<GoodsReceiptLine> GoodsReceiptLines => Set<GoodsReceiptLine>();
    public DbSet<InspectionSession> InspectionSessions => Set<InspectionSession>();
    public DbSet<InspectionLine> InspectionLines => Set<InspectionLine>();
    public DbSet<Discrepancy> Discrepancies => Set<Discrepancy>();
    public DbSet<SupplierReturn> SupplierReturns => Set<SupplierReturn>();
    public DbSet<SupplierReturnLine> SupplierReturnLines => Set<SupplierReturnLine>();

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

    private void EnforceBranchScopeOnWrite()
    {
        var hasBranchOwned = ChangeTracker.Entries<ExpectedDelivery>()
            .Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<GoodsReceipt>()
                .Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<InspectionSession>()
                .Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<Discrepancy>()
                .Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<SupplierReturn>()
                .Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted);
        if (!hasBranchOwned)
        {
            return;
        }

        if (_branchScope.IsSystem || _branchScope.IsCompanyWide)
        {
            return;
        }

        foreach (var entry in ChangeTracker.Entries<ExpectedDelivery>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified))
        {
            if (!_branchScope.CanAccess(entry.Entity.BranchId))
            {
                throw new InvalidOperationException(
                    "Branch scope rejected: creating or modifying an ExpectedDelivery outside the caller's scope (BRN-010).");
            }
        }

        foreach (var entry in ChangeTracker.Entries<GoodsReceipt>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified))
        {
            if (!_branchScope.CanAccess(entry.Entity.BranchId))
            {
                throw new InvalidOperationException(
                    "Branch scope rejected: creating or modifying a GoodsReceipt outside the caller's scope (BRN-010).");
            }
        }

        foreach (var entry in ChangeTracker.Entries<Discrepancy>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified))
        {
            if (!_branchScope.CanAccess(entry.Entity.BranchId))
            {
                throw new InvalidOperationException(
                    "Branch scope rejected: creating or modifying a Discrepancy outside the caller's scope (BRN-010).");
            }
        }

        foreach (var entry in ChangeTracker.Entries<SupplierReturn>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified))
        {
            if (!_branchScope.CanAccess(entry.Entity.BranchId))
            {
                throw new InvalidOperationException(
                    "Branch scope rejected: creating or modifying a SupplierReturn outside the caller's scope (BRN-010).");
            }
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<ExpectedDelivery>(e =>
        {
            e.ToTable("ExpectedDelivery");
            e.HasKey(x => x.Id);
            e.Property(x => x.Status).HasMaxLength(30).IsRequired(); // DM-5
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => new { x.BranchId, x.Status });
            e.HasQueryFilter(x =>
                _branchScope.IsSystem ||
                _branchScope.IsCompanyWide ||
                (_branchScope.BranchIds.Count > 0 && _branchScope.BranchIds.Contains(x.BranchId)));
        });

        modelBuilder.Entity<ExpectedDeliveryLine>(e =>
        {
            e.ToTable("ExpectedDeliveryLine", t =>
            {
                t.HasCheckConstraint("CK_ExpectedDeliveryLine_ExpectedQty_Positive", "[ExpectedQty] > 0");
                t.HasCheckConstraint("CK_ExpectedDeliveryLine_ReceivedQty_NonNegative", "[ReceivedQty] >= 0");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.ExpectedQty).HasPrecision(18, 4); // DM-2 qty scale 4
            e.Property(x => x.ReceivedQty).HasPrecision(18, 4);
            e.Property(x => x.Unit).HasMaxLength(20).IsRequired();
            e.HasOne<ExpectedDelivery>()
                .WithMany(x => x.Lines)
                .HasForeignKey(x => x.ExpectedDeliveryId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.ExpectedDeliveryId);
        });

        modelBuilder.Entity<GoodsReceipt>(e =>
        {
            e.ToTable("GoodsReceipt");
            e.HasKey(x => x.Id);
            e.Property(x => x.Status).HasMaxLength(30).IsRequired(); // DM-5
            e.Property(x => x.ReceiptNumber).HasMaxLength(50);
            e.Property(x => x.DeliveryNote).HasMaxLength(100);
            e.Property(x => x.Carrier).HasMaxLength(100);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => new { x.BranchId, x.Status });
            e.HasIndex(x => new { x.WarehouseId, x.Status });
            e.HasQueryFilter(x =>
                _branchScope.IsSystem ||
                _branchScope.IsCompanyWide ||
                (_branchScope.BranchIds.Count > 0 && _branchScope.BranchIds.Contains(x.BranchId)));
        });

        modelBuilder.Entity<GoodsReceiptLine>(e =>
        {
            e.ToTable("GoodsReceiptLine", t =>
            {
                t.HasCheckConstraint("CK_GoodsReceiptLine_ReceivedQty_Positive", "[ReceivedQty] > 0");
                t.HasCheckConstraint("CK_GoodsReceiptLine_RejectedQty_NonNegative", "[RejectedQty] >= 0");
                t.HasCheckConstraint("CK_GoodsReceiptLine_UnitCost_NonNegative", "[UnitCost] >= 0");
                t.HasCheckConstraint("CK_GoodsReceiptLine_InspectedQty_NonNegative", "[InspectedQty] >= 0");
                t.HasCheckConstraint("CK_GoodsReceiptLine_AcceptedQty_NonNegative", "[AcceptedQty] >= 0");
                t.HasCheckConstraint("CK_GoodsReceiptLine_PutawayQty_NonNegative", "[PutawayQty] >= 0");
                t.HasCheckConstraint("CK_GoodsReceiptLine_InspectedQty_NotExceedReceived", "[InspectedQty] <= [ReceivedQty]");
                t.HasCheckConstraint("CK_GoodsReceiptLine_InspectedQty_Equals_AcceptedPlusRejected", "[InspectedQty] = [AcceptedQty] + [RejectedQty]");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.ReceivedQty).HasPrecision(18, 4); // DM-2 qty scale 4
            e.Property(x => x.RejectedQty).HasPrecision(18, 4);
            e.Property(x => x.UnitCost).HasPrecision(18, 8); // WAC-09 scale 8
            e.Property(x => x.Unit).HasMaxLength(20).IsRequired();
            e.Property(x => x.LotNumber).HasMaxLength(50);
            e.Property(x => x.SerialNumber).HasMaxLength(100);
            e.Property(x => x.Condition).HasMaxLength(50);
            e.HasOne(x => x.GoodsReceipt)
                .WithMany(x => x.Lines)
                .HasForeignKey(x => x.GoodsReceiptId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.GoodsReceiptId);
            e.HasIndex(x => new { x.PurchaseOrderId, x.ProductId });
        });

        modelBuilder.Entity<GoodsReceiptLine>(e =>
        {
            e.Property(x => x.InspectedQty).HasPrecision(18, 4); // DM-2 qty scale 4
            e.Property(x => x.AcceptedQty).HasPrecision(18, 4);
            e.Property(x => x.PutawayQty).HasPrecision(18, 4); // DM-2 qty scale 4 (INB-060)
        });

        modelBuilder.Entity<InspectionSession>(e =>
        {
            e.ToTable("InspectionSession");
            e.HasKey(x => x.Id);
            e.Property(x => x.Status).HasMaxLength(20).IsRequired();
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => x.GoodsReceiptId);
            e.HasOne<GoodsReceipt>()
                .WithMany()
                .HasForeignKey(x => x.GoodsReceiptId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<InspectionLine>(e =>
        {
            e.ToTable("InspectionLine", t =>
            {
                t.HasCheckConstraint("CK_InspectionLine_AcceptedQtyDelta_NonNegative", "[AcceptedQtyDelta] >= 0");
                t.HasCheckConstraint("CK_InspectionLine_RejectedQtyDelta_NonNegative", "[RejectedQtyDelta] >= 0");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.AcceptedQtyDelta).HasPrecision(18, 4);
            e.Property(x => x.RejectedQtyDelta).HasPrecision(18, 4);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => x.InspectionSessionId);
            e.HasIndex(x => x.GoodsReceiptLineId);
            e.HasOne<InspectionSession>()
                .WithMany(x => x.Lines)
                .HasForeignKey(x => x.InspectionSessionId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Discrepancy>(e =>
        {
            e.ToTable("Discrepancy", t =>
            {
                t.HasCheckConstraint("CK_Discrepancy_Quantity_Positive", "[Quantity] > 0");
                t.HasCheckConstraint("CK_Discrepancy_Type_Valid",
                    "[DiscrepancyType] IN ('shortage', 'excess', 'wrong_item', 'damage', 'missing_docs')");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.DiscrepancyType).HasMaxLength(20).IsRequired(); // DM-5
            e.Property(x => x.Evidence).HasMaxLength(1000).IsRequired();
            e.Property(x => x.Quantity).HasPrecision(18, 4); // DM-2 qty scale 4
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => x.GoodsReceiptLineId);
            e.HasIndex(x => x.BranchId);
            e.HasQueryFilter(x =>
                _branchScope.IsSystem ||
                _branchScope.IsCompanyWide ||
                (_branchScope.BranchIds.Count > 0 && _branchScope.BranchIds.Contains(x.BranchId)));
        });

        modelBuilder.Entity<SupplierReturn>(e =>
        {
            e.ToTable("SupplierReturn", t =>
            {
                t.HasCheckConstraint("CK_SupplierReturn_Status_Valid",
                    "[Status] IN ('Draft', 'Approved', 'Shipped', 'Confirmed by Supplier', 'Closed', 'Cancelled')");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Status).HasMaxLength(30).IsRequired(); // DM-5
            e.Property(x => x.ReturnNumber).HasMaxLength(50);
            e.Property(x => x.Reason).HasMaxLength(1000).IsRequired();
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => new { x.BranchId, x.Status });
            e.HasIndex(x => new { x.SupplierId, x.Status });
            e.HasQueryFilter(x =>
                _branchScope.IsSystem ||
                _branchScope.IsCompanyWide ||
                (_branchScope.BranchIds.Count > 0 && _branchScope.BranchIds.Contains(x.BranchId)));
        });

        modelBuilder.Entity<SupplierReturnLine>(e =>
        {
            e.ToTable("SupplierReturnLine", t =>
            {
                t.HasCheckConstraint("CK_SupplierReturnLine_Quantity_Positive", "[Quantity] > 0");
                t.HasCheckConstraint("CK_SupplierReturnLine_UnitCost_NonNegative", "[UnitCost] >= 0");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Quantity).HasPrecision(18, 4); // DM-2 qty scale 4
            e.Property(x => x.UnitCost).HasPrecision(18, 8); // WAC-09 scale 8
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasOne(x => x.SupplierReturn)
                .WithMany(x => x.Lines)
                .HasForeignKey(x => x.SupplierReturnId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.SupplierReturnId);
            e.HasIndex(x => x.GoodsReceiptLineId);
        });
    }
}
