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

    // A2-1: RFQ, Quote, PurchaseOrder (PRC-020–023, PRC-030–033, PRC-050–058)
    public DbSet<Rfq> Rfqs => Set<Rfq>();
    public DbSet<RfqLine> RfqLines => Set<RfqLine>();
    public DbSet<Quote> Quotes => Set<Quote>();
    public DbSet<QuoteLine> QuoteLines => Set<QuoteLine>();
    public DbSet<PurchaseOrder> PurchaseOrders => Set<PurchaseOrder>();
    public DbSet<PurchaseOrderLine> PurchaseOrderLines => Set<PurchaseOrderLine>();

    // PRC-057: expected date history
    public DbSet<PurchaseOrderExpectedDateHistory> PurchaseOrderExpectedDateHistories => Set<PurchaseOrderExpectedDateHistory>();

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

        // A2-1: Rfq (PRC-020, PRC-021)
        modelBuilder.Entity<Rfq>(e =>
        {
            e.ToTable("Rfq");
            e.HasKey(x => x.Id);
            e.Property(x => x.RfqNumber).HasMaxLength(50);
            e.HasIndex(x => x.RfqNumber).IsUnique().HasFilter("[RfqNumber] IS NOT NULL");
            e.Property(x => x.Status).HasMaxLength(30).IsRequired(); // DM-5
            e.Property(x => x.Justification).HasMaxLength(1000);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => new { x.BranchId, x.Status });
            e.HasQueryFilter(x =>
                _branchScope.IsSystem ||
                _branchScope.IsCompanyWide ||
                (_branchScope.BranchIds.Count > 0 && _branchScope.BranchIds.Contains(x.BranchId)));
        });

        modelBuilder.Entity<RfqLine>(e =>
        {
            e.ToTable("RfqLine", t =>
            {
                t.HasCheckConstraint("CK_RfqLine_Qty_Positive", "[Qty] > 0");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Qty).HasPrecision(18, 4); // DM-2 qty scale 4
            e.Property(x => x.Unit).HasMaxLength(20).IsRequired();
            e.HasOne<Rfq>()
                .WithMany(x => x.Lines)
                .HasForeignKey(x => x.RfqId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.RfqId);
        });

        // A2-1: Quote (PRC-022)
        modelBuilder.Entity<Quote>(e =>
        {
            e.ToTable("Quote");
            e.HasKey(x => x.Id);
            e.Property(x => x.Price).HasPrecision(18, 4); // DM-2 qty scale 4
            e.Property(x => x.Qty).HasPrecision(18, 4);
            e.Property(x => x.Terms).HasMaxLength(1000);
            e.Property(x => x.Status).HasMaxLength(30).IsRequired(); // DM-5
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => x.RfqId);
            e.HasIndex(x => x.Status);
        });

        modelBuilder.Entity<QuoteLine>(e =>
        {
            e.ToTable("QuoteLine");
            e.HasKey(x => x.Id);
            e.Property(x => x.Qty).HasPrecision(18, 4); // DM-2 qty scale 4
            e.Property(x => x.Unit).HasMaxLength(20).IsRequired();
            e.HasOne<Quote>()
                .WithMany(x => x.Lines)
                .HasForeignKey(x => x.QuoteId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.QuoteId);
        });

        // A2-1: PurchaseOrder (PRC-050, PRC-051)
        modelBuilder.Entity<PurchaseOrder>(e =>
        {
            e.ToTable("PurchaseOrder");
            e.HasKey(x => x.Id);
            e.Property(x => x.PoNumber).HasMaxLength(50);
            e.HasIndex(x => x.PoNumber).IsUnique().HasFilter("[PoNumber] IS NOT NULL");
            e.Property(x => x.Status).HasMaxLength(30).IsRequired(); // DM-5
            e.Property(x => x.Source).HasMaxLength(20).IsRequired();
            e.Property(x => x.Justification).HasMaxLength(1000);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => new { x.BranchId, x.Status });
            e.HasQueryFilter(x =>
                _branchScope.IsSystem ||
                _branchScope.IsCompanyWide ||
                (_branchScope.BranchIds.Count > 0 && _branchScope.BranchIds.Contains(x.BranchId)));
        });

        modelBuilder.Entity<PurchaseOrderLine>(e =>
        {
            e.ToTable("PurchaseOrderLine", t =>
            {
                t.HasCheckConstraint("CK_PurchaseOrderLine_OrderedQty_Positive", "[OrderedQty] > 0");
                t.HasCheckConstraint("CK_PurchaseOrderLine_ReceivedQty_NonNegative", "[ReceivedQty] >= 0");
                t.HasCheckConstraint("CK_PurchaseOrderLine_RejectedQty_NonNegative", "[RejectedQty] >= 0");
                t.HasCheckConstraint("CK_PurchaseOrderLine_InvoicedQty_NonNegative", "[InvoicedQty] >= 0");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.OrderedQty).HasPrecision(18, 4); // DM-2 qty scale 4
            e.Property(x => x.Price).HasPrecision(18, 4);
            e.Property(x => x.Tax).HasPrecision(18, 4);
            e.Property(x => x.ReceivedQty).HasPrecision(18, 4);
            e.Property(x => x.RejectedQty).HasPrecision(18, 4);
            e.Property(x => x.InvoicedQty).HasPrecision(18, 4);
            e.Property(x => x.Unit).HasMaxLength(20).IsRequired();
            e.HasOne<PurchaseOrder>()
                .WithMany(x => x.Lines)
                .HasForeignKey(x => x.PurchaseOrderId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.PurchaseOrderId);
        });

        // PRC-057: PurchaseOrderExpectedDateHistory
        modelBuilder.Entity<PurchaseOrderExpectedDateHistory>(e =>
        {
            e.ToTable("PurchaseOrderExpectedDateHistory");
            e.HasKey(x => x.Id);
            e.Property(x => x.Reason).HasMaxLength(500).IsRequired();
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => x.PurchaseOrderId);
            e.HasIndex(x => x.ChangedAt);
        });
    }
}