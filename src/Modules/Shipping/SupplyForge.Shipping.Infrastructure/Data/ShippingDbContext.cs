using Microsoft.EntityFrameworkCore;
using SupplyForge.Shipping.Domain;

namespace SupplyForge.Shipping.Infrastructure.Data;

/// <summary>
/// Shipping module DbContext (ADR-001, ADR-003). Owns the <c>shipping</c> schema.
/// A4 implements the carrier master (SHP-001) only; shipments, tracking and
/// delivery (SHP-010…032) depend on Dispatch (FUL-030…032) which consumes
/// reservations (D-14) and are intentionally not modelled yet.
/// <para>
/// Carriers are company-wide master data (not branch-owned), so there is no
/// branch query filter here. When branch-owned shipments are added they will
/// carry a <c>BranchId</c> and the module will add the same fail-closed branch
/// enforcement used by Sales/Inventory (BRN-010, Q-E).
/// </para>
/// </summary>
public class ShippingDbContext : DbContext
{
    public const string Schema = "shipping";

    public ShippingDbContext(DbContextOptions<ShippingDbContext> options)
        : base(options)
    {
    }

    public DbSet<Carrier> Carriers => Set<Carrier>();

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
    }
}