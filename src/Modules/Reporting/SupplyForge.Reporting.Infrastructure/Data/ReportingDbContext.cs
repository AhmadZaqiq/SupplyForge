using Microsoft.EntityFrameworkCore;
using SupplyForge.Reporting.Domain;

namespace SupplyForge.Reporting.Infrastructure.Data;

/// <summary>
/// Reporting module DbContext (B3). Owns the reporting read model:
/// StockLevel, StockMovementHistory, ReportMetadata. Event-only — no
/// operational writes, no cross-module table access (MOD-6).
/// </summary>
public class ReportingDbContext : DbContext
{
    public const string Schema = "reporting";

    public ReportingDbContext(DbContextOptions<ReportingDbContext> options)
        : base(options)
    {
    }

    public DbSet<StockLevel> StockLevels => Set<StockLevel>();
    public DbSet<StockMovementHistory> StockMovementHistories => Set<StockMovementHistory>();
    public DbSet<ReportMetadata> ReportMetadata => Set<ReportMetadata>();
    public DbSet<InvoiceGenerationSummary> InvoiceGenerationSummaries => Set<InvoiceGenerationSummary>();
    public DbSet<ExecutiveDashboard> ExecutiveDashboards => Set<ExecutiveDashboard>();
    public DbSet<PurchaseOrderComparison> PurchaseOrderComparisons => Set<PurchaseOrderComparison>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<StockLevel>(e =>
        {
            e.ToTable("StockLevel");
            e.HasKey(x => new { x.ProductId, x.WarehouseId, x.LocationId });
            e.Property(x => x.BranchId).IsRequired();
            e.Property(x => x.OnHand).HasPrecision(18, 4);
            e.Property(x => x.Reserved).HasPrecision(18, 4);
            e.Property(x => x.AvgCost).HasPrecision(18, 8);
            e.Property(x => x.StockValue).HasPrecision(18, 4);
            e.Property(x => x.StockBalanceVersion).IsRequired();
            e.Property(x => x.ProductCostVersion).IsRequired();
        });

        modelBuilder.Entity<StockMovementHistory>(e =>
        {
            e.ToTable("StockMovementHistory");
            e.HasKey(x => x.MovementId);
            e.Property(x => x.MovementType).HasMaxLength(30).IsRequired();
            e.Property(x => x.Qty).HasPrecision(18, 4);
            e.Property(x => x.UnitCost).HasPrecision(18, 8);
            e.Property(x => x.OccurredAt).IsRequired();
            e.Property(x => x.SourceDocumentType).HasMaxLength(50);
            e.Property(x => x.SourceDocumentId);
            e.Property(x => x.BranchId).IsRequired();
            e.HasIndex(x => new { x.WarehouseId, x.OccurredAt });
            e.HasIndex(x => x.OccurredAt);
        });

        modelBuilder.Entity<ReportMetadata>(e =>
        {
            e.ToTable("ReportMetadata");
            e.HasKey(x => x.ReportName);
            e.Property(x => x.ReportName).HasMaxLength(100).IsRequired();
            e.Property(x => x.LastUpdatedAt).IsRequired();
        });

        modelBuilder.Entity<InvoiceGenerationSummary>(e =>
        {
            e.ToTable("InvoiceGenerationSummary");
            e.HasKey(x => x.DispatchId);
            e.Property(x => x.Status).HasMaxLength(40).IsRequired();
            e.Property(x => x.FailureCount).IsRequired();
            e.Property(x => x.LastAttemptNumber).IsRequired();
            e.Property(x => x.BranchId).IsRequired();
            e.Property(x => x.CustomerId).IsRequired();
        });

        modelBuilder.Entity<ExecutiveDashboard>(e =>
        {
            e.ToTable("ExecutiveDashboard");
            e.HasKey(x => x.BranchId);
            e.Property(x => x.StockValue).HasPrecision(18, 4).IsRequired();
            e.Property(x => x.FailureCount).IsRequired();
        });

        modelBuilder.Entity<PurchaseOrderComparison>(e =>
        {
            e.ToTable("PurchaseOrderComparison");
            e.HasKey(x => new { x.PurchaseOrderId, x.ProductId });
            e.Property(x => x.BranchId).IsRequired();
            e.Property(x => x.OrderedQty).HasPrecision(18, 4).IsRequired();
            e.Property(x => x.ReceivedQty).HasPrecision(18, 4).IsRequired();
            e.Property(x => x.InvoicedQty).HasPrecision(18, 4);
            e.Property(x => x.PromisedDate).IsRequired();
            e.Property(x => x.ActualDate);
            e.Property(x => x.QuotedPrice).HasPrecision(18, 4).IsRequired();
            e.Property(x => x.InvoicedPrice).HasPrecision(18, 4);
            e.HasIndex(x => x.ProductId);
            e.HasIndex(x => x.BranchId);
        });
    }
}
