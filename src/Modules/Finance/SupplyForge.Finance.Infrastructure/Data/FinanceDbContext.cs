using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.PlatformCore.Contracts.Security;

namespace SupplyForge.Finance.Infrastructure.Data;

/// <summary>
/// Finance module DbContext (ADR-001, ADR-003). Owns the <c>finance</c> schema:
/// InvoiceGeneration and InvoiceGenerationAttempt (B1).
/// No other module may read or write these tables (MOD-1) — cross-module
/// access goes through Finance's public contracts (ICreditExposureQuery,
/// IReserveCredit, IReleaseCredit).
/// <para>
/// Branch ownership (BRN-010, Q-E): invoice generation is branch-owned via
/// BranchId (derived from the sales order). Writes outside the caller's scope
/// are rejected fail-closed; an EF global query filter hides out-of-scope rows.
/// System/company-wide scope sees all.
/// </para>
/// </summary>
public class FinanceDbContext : DbContext
{
    public const string Schema = "finance";

    private readonly ICurrentBranchScope _branchScope;

    public FinanceDbContext(DbContextOptions<FinanceDbContext> options, ICurrentBranchScope branchScope)
        : base(options)
    {
        _branchScope = branchScope;
    }

    public DbSet<InvoiceGeneration> InvoiceGenerations => Set<InvoiceGeneration>();
    public DbSet<InvoiceGenerationAttempt> InvoiceGenerationAttempts => Set<InvoiceGenerationAttempt>();
    public DbSet<ReconciliationReport> ReconciliationReports => Set<ReconciliationReport>();
    public DbSet<ReconciliationMismatch> ReconciliationMismatches => Set<ReconciliationMismatch>();
    public DbSet<SupplierInvoice> SupplierInvoices => Set<SupplierInvoice>();
    public DbSet<SupplierInvoiceLine> SupplierInvoiceLines => Set<SupplierInvoiceLine>();
    public DbSet<CreditNote> CreditNotes => Set<CreditNote>();
    public DbSet<CreditNoteLine> CreditNoteLines => Set<CreditNoteLine>();
    public DbSet<SupplierPayment> SupplierPayments => Set<SupplierPayment>();
    public DbSet<SupplierPaymentAllocation> SupplierPaymentAllocations => Set<SupplierPaymentAllocation>();
    public DbSet<SupplierPaymentReversal> SupplierPaymentReversals => Set<SupplierPaymentReversal>();
    public DbSet<SupplierReturnExpectation> SupplierReturnExpectations => Set<SupplierReturnExpectation>();
    public DbSet<CustomerCreditExposure> CustomerCreditExposures => Set<CustomerCreditExposure>();
    public DbSet<CreditReservation> CreditReservations => Set<CreditReservation>();
    public DbSet<CustomerPayment> CustomerPayments => Set<CustomerPayment>();
    public DbSet<CustomerPaymentReversal> CustomerPaymentReversals => Set<CustomerPaymentReversal>();
    public DbSet<CustomerPaymentAllocation> CustomerPaymentAllocations => Set<CustomerPaymentAllocation>();
    public DbSet<CustomerCreditNote> CustomerCreditNotes => Set<CustomerCreditNote>();
    public DbSet<CustomerInvoice> CustomerInvoices => Set<CustomerInvoice>();
    public DbSet<CustomerInvoiceLine> CustomerInvoiceLines => Set<CustomerInvoiceLine>();
    public DbSet<InvoiceGenerationLine> InvoiceGenerationLines => Set<InvoiceGenerationLine>();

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

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        EnforceBranchScopeOnWrite();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        EnforceBranchScopeOnWrite();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    private void EnforceBranchScopeOnWrite()
    {
        var hasBranchOwned = ChangeTracker.Entries<InvoiceGeneration>()
            .Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<InvoiceGenerationAttempt>()
                .Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<ReconciliationReport>()
                .Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<ReconciliationMismatch>()
                .Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<SupplierInvoice>()
                .Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<SupplierInvoiceLine>()
                .Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<CreditNote>()
                .Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<CreditNoteLine>()
                .Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<SupplierReturnExpectation>()
                .Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<CustomerInvoice>()
                .Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<CustomerCreditNote>()
                .Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<CustomerInvoiceLine>()
                .Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<InvoiceGenerationLine>()
                .Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted);
        if (!hasBranchOwned)
        {
            return;
        }

        if (_branchScope.IsSystem || _branchScope.IsCompanyWide)
        {
            return;
        }

        foreach (var entry in ChangeTracker.Entries<InvoiceGeneration>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified))
        {
            if (!_branchScope.CanAccess(entry.Entity.BranchId))
            {
                throw new InvalidOperationException(
                    "Branch scope rejected: creating or modifying an InvoiceGeneration outside the caller's scope (BRN-010).");
            }
        }

        foreach (var entry in ChangeTracker.Entries<InvoiceGenerationAttempt>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
        {
            // Attempts inherit branch scope from their parent InvoiceGeneration;
            // the parent is validated above.
        }

        foreach (var entry in ChangeTracker.Entries<InvoiceGenerationLine>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
        {
            // Snapshot lines inherit branch scope from their parent
            // InvoiceGeneration; the parent is validated above.
        }

        foreach (var entry in ChangeTracker.Entries<ReconciliationMismatch>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
        {
            if (!_branchScope.CanAccess(entry.Entity.BranchId))
            {
                throw new InvalidOperationException(
                    "Branch scope rejected: creating or modifying a ReconciliationMismatch outside the caller's scope (BRN-010).");
            }
        }

        foreach (var entry in ChangeTracker.Entries<ReconciliationReport>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified))
        {
            if (!_branchScope.CanAccess(entry.Entity.BranchId))
            {
                throw new InvalidOperationException(
                    "Branch scope rejected: creating or modifying a ReconciliationReport outside the caller's scope (BRN-010).");
            }
        }

        foreach (var entry in ChangeTracker.Entries<SupplierInvoice>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified))
        {
            if (!_branchScope.CanAccess(entry.Entity.BranchId))
            {
                throw new InvalidOperationException(
                    "Branch scope rejected: creating or modifying a SupplierInvoice outside the caller's scope (BRN-010).");
            }
        }

        foreach (var entry in ChangeTracker.Entries<SupplierInvoiceLine>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
        {
            // Lines inherit branch scope from their parent SupplierInvoice;
            // the parent is validated above.
        }

        foreach (var entry in ChangeTracker.Entries<CreditNote>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified))
        {
            if (!_branchScope.CanAccess(entry.Entity.BranchId))
            {
                throw new InvalidOperationException(
                    "Branch scope rejected: creating or modifying a CreditNote outside the caller's scope (BRN-010).");
            }
        }

        foreach (var entry in ChangeTracker.Entries<CreditNoteLine>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
        {
            // Lines inherit branch scope from their parent CreditNote;
            // the parent is validated above.
        }

        foreach (var entry in ChangeTracker.Entries<SupplierReturnExpectation>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified))
        {
            if (!_branchScope.CanAccess(entry.Entity.BranchId))
            {
                throw new InvalidOperationException(
                    "Branch scope rejected: creating or modifying a SupplierReturnExpectation outside the caller's scope (BRN-010).");
            }
        }

        foreach (var entry in ChangeTracker.Entries<SupplierPayment>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified))
        {
            if (!_branchScope.CanAccess(entry.Entity.RecordingBranchId))
            {
                throw new InvalidOperationException(
                    "Branch scope rejected: creating or modifying a SupplierPayment outside the caller's scope (BRN-010).");
            }
        }

        foreach (var entry in ChangeTracker.Entries<SupplierPaymentAllocation>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
        {
            // Allocations inherit branch scope from their parent SupplierPayment;
            // the parent is validated above.
        }

        foreach (var entry in ChangeTracker.Entries<SupplierPaymentReversal>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
        {
            // Reversals inherit branch scope from their original payment.
        }

        foreach (var entry in ChangeTracker.Entries<CustomerPayment>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified))
        {
            if (!_branchScope.CanAccess(entry.Entity.RecordingBranchId))
            {
                throw new InvalidOperationException(
                    "Branch scope rejected: creating or modifying a CustomerPayment outside the caller's scope (BRN-010).");
            }
        }

        foreach (var entry in ChangeTracker.Entries<CustomerPaymentReversal>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
        {
            // Reversals inherit branch scope from their original payment.
        }

        foreach (var entry in ChangeTracker.Entries<CustomerInvoice>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified))
        {
            if (!_branchScope.CanAccess(entry.Entity.BranchId))
            {
                throw new InvalidOperationException(
                    "Branch scope rejected: creating or modifying a CustomerInvoice outside the caller's scope (BRN-010).");
            }
        }

        foreach (var entry in ChangeTracker.Entries<CustomerCreditNote>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified))
        {
            if (!_branchScope.CanAccess(entry.Entity.BranchId))
            {
                throw new InvalidOperationException(
                    "Branch scope rejected: creating or modifying a CustomerCreditNote outside the caller's scope (BRN-010).");
            }
        }

        foreach (var entry in ChangeTracker.Entries<CustomerInvoiceLine>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
        {
            // Lines inherit branch scope from their parent CustomerInvoice;
            // the parent is validated above.
        }

        foreach (var entry in ChangeTracker.Entries<CustomerPaymentAllocation>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
        {
            // Allocations inherit branch scope from their parent CustomerPayment;
            // the parent is validated above.
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<InvoiceGeneration>(e =>
        {
            e.ToTable("InvoiceGeneration", t =>
            {
                t.HasCheckConstraint("CK_InvoiceGeneration_Status_Valid",
                    "[Status] IN ('NotStarted', 'Pending', 'Succeeded', 'Failed', 'Skipped', 'AwaitingInvoice')");
                t.HasCheckConstraint("CK_InvoiceGeneration_Skip_Requires_Reason",
                    "([Status] <> 'Skipped') OR ([SkipReason] IS NOT NULL AND [SkipComment] IS NOT NULL)");
                // FIN-027/OWNER §7 item 3 (owner decision D7): a Succeeded
                // generation must link its CustomerInvoice at the SQL level.
                t.HasCheckConstraint("CK_InvoiceGeneration_Succeeded_HasInvoice",
                    "[Status] <> 'Succeeded' OR [CustomerInvoiceId] IS NOT NULL");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Status).HasMaxLength(20).IsRequired()
                .HasConversion<string>(); // FIN-027 status set stored as varchar
            e.Property(x => x.SkipReason).HasMaxLength(100);
            e.Property(x => x.SkipComment).HasMaxLength(1000);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => x.DispatchId).IsUnique(); // FIN-028: one row per DispatchId
            e.HasIndex(x => x.BranchId);
            e.HasIndex(x => x.Status);
            e.HasQueryFilter(x =>
                _branchScope.IsSystem ||
                _branchScope.IsCompanyWide ||
                (_branchScope.BranchIds.Count > 0 && _branchScope.BranchIds.Contains(x.BranchId)));
        });

        modelBuilder.Entity<InvoiceGenerationAttempt>(e =>
        {
            e.ToTable("InvoiceGenerationAttempt", t =>
            {
                t.HasCheckConstraint("CK_InvoiceGenerationAttempt_Status_Valid",
                    "[Status] IN ('Succeeded', 'Failed', 'Processed')");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Status).HasMaxLength(20).IsRequired();
            e.Property(x => x.Error).HasMaxLength(1000);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => x.InvoiceGenerationId);
            e.HasOne<InvoiceGeneration>()
                .WithMany()
                .HasForeignKey(x => x.InvoiceGenerationId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<InvoiceGenerationLine>(e =>
        {
            e.ToTable("InvoiceGenerationLine");
            e.HasKey(x => x.Id);
            e.Property(x => x.Qty).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.UnitPrice).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.Discount).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.TaxRate).HasColumnType("decimal(18,6)").IsRequired();
            e.Property(x => x.SalesOrderQty).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.SalesOrderNetAmount).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.SalesOrderTaxAmount).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.SalesOrderTotalAmount).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => x.InvoiceGenerationId);
            e.HasOne<InvoiceGeneration>()
                .WithMany()
                .HasForeignKey(x => x.InvoiceGenerationId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CustomerInvoice>(e =>
        {
            e.ToTable("CustomerInvoice", t =>
            {
                t.HasCheckConstraint("CK_CustomerInvoice_Status_Valid",
                    "[Status] IN ('Draft', 'Issued', 'PartiallyPaid', 'Paid', 'Void')");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.InvoiceNumber).HasMaxLength(100).IsRequired();
            e.Property(x => x.Subtotal).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.TaxAmount).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.ShippingAmount).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.TotalAmount).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.RowVersion).IsRowVersion();
            e.Property(x => x.Status).HasMaxLength(20).IsRequired()
                .HasConversion<string>();
            e.HasIndex(x => x.BranchId);
            e.HasIndex(x => x.Status);
            e.HasIndex(x => x.SalesOrderId);
            // FIN-028: at most one customer invoice per dispatch.
            e.HasIndex(x => x.DispatchId).IsUnique();
            e.HasIndex(x => x.InvoiceNumber).IsUnique();
            e.HasQueryFilter(x =>
                _branchScope.IsSystem ||
                _branchScope.IsCompanyWide ||
                (_branchScope.BranchIds.Count > 0 && _branchScope.BranchIds.Contains(x.BranchId)));
        });

        modelBuilder.Entity<CustomerInvoiceLine>(e =>
        {
            e.ToTable("CustomerInvoiceLine");
            e.HasKey(x => x.Id);
            e.Property(x => x.Qty).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.UnitPrice).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.Discount).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.TaxRate).HasColumnType("decimal(18,6)").IsRequired();
            e.Property(x => x.NetAmount).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.TaxAmount).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.TotalAmount).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => x.InvoiceId);
            e.HasOne<CustomerInvoice>()
                .WithMany(x => x.Lines)
                .HasForeignKey(x => x.InvoiceId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ReconciliationReport>(e =>
        {
            e.ToTable("ReconciliationReport");
            e.HasKey(x => x.Id);
            e.Property(x => x.BranchId).IsRequired();
            e.Property(x => x.RunAt).IsRequired();
            e.Property(x => x.WindowStart).IsRequired();
            e.Property(x => x.WindowEnd).IsRequired();
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => x.BranchId);
            e.HasIndex(x => x.RunAt);
            e.HasQueryFilter(x =>
                _branchScope.IsSystem ||
                _branchScope.IsCompanyWide ||
                (_branchScope.BranchIds.Count > 0 && _branchScope.BranchIds.Contains(x.BranchId)));
        });

        modelBuilder.Entity<ReconciliationMismatch>(e =>
        {
            e.ToTable("ReconciliationMismatch");
            e.HasKey(x => x.Id);
            e.Property(x => x.ReportId).IsRequired();
            e.Property(x => x.DispatchId).IsRequired();
            e.Property(x => x.BranchId).IsRequired();
            e.Property(x => x.Status).HasMaxLength(20).IsRequired();
            e.Property(x => x.SkipReason).HasMaxLength(100);
            e.Property(x => x.Severity).HasMaxLength(10).IsRequired();
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => x.ReportId);
            e.HasIndex(x => x.BranchId);
            e.HasIndex(x => x.DispatchId);
            e.HasQueryFilter(x =>
                _branchScope.IsSystem ||
                _branchScope.IsCompanyWide ||
                (_branchScope.BranchIds.Count > 0 && _branchScope.BranchIds.Contains(x.BranchId)));
        });

        modelBuilder.Entity<SupplierInvoice>(e =>
        {
            e.ToTable("SupplierInvoice", t =>
            {
                t.HasCheckConstraint("CK_SupplierInvoice_Status_Valid",
                    "[Status] IN ('Draft', 'Matched', 'Mismatch', 'Approved', 'PartiallyPaid', 'Paid', 'Disputed', 'Cancelled')");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.InvoiceNumber).HasMaxLength(100).IsRequired();
            e.Property(x => x.TaxAmount).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.TotalAmount).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.RowVersion).IsRowVersion();
            e.Property(x => x.Status).HasMaxLength(20).IsRequired()
                .HasConversion<string>();
            e.HasIndex(x => x.BranchId);
            e.HasIndex(x => x.Status);
            // FIN-002: same supplier + invoice number is unique
            e.HasIndex(x => new { x.SupplierId, x.InvoiceNumber }).IsUnique();
            e.HasQueryFilter(x =>
                _branchScope.IsSystem ||
                _branchScope.IsCompanyWide ||
                (_branchScope.BranchIds.Count > 0 && _branchScope.BranchIds.Contains(x.BranchId)));
        });

        modelBuilder.Entity<SupplierInvoiceLine>(e =>
        {
            e.ToTable("SupplierInvoiceLine");
            e.HasKey(x => x.Id);
            e.Property(x => x.Qty).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.UnitPrice).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.Discount).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.Tax).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.LineTotal).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.RowVersion).IsRowVersion();
            e.Property(x => x.MatchStatus).HasMaxLength(20).IsRequired()
                .HasConversion<string>();
            e.HasIndex(x => x.InvoiceId);
            e.HasOne<SupplierInvoice>()
                .WithMany(x => x.Lines)
                .HasForeignKey(x => x.InvoiceId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CreditNote>(e =>
        {
            e.ToTable("CreditNote", t =>
            {
                t.HasCheckConstraint("CK_CreditNote_Type_Valid",
                    "[Type] IN ('Credit', 'Debit')");
                t.HasCheckConstraint("CK_CreditNote_Status_Valid",
                    "[Status] IN ('Draft', 'Issued', 'Applied', 'Voided')");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.NoteNumber).HasMaxLength(100).IsRequired();
            e.Property(x => x.Amount).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.Reason).HasMaxLength(1000).IsRequired();
            e.Property(x => x.RowVersion).IsRowVersion();
            e.Property(x => x.Status).HasMaxLength(20).IsRequired()
                .HasConversion<string>();
            e.Property(x => x.Type).HasMaxLength(10).IsRequired()
                .HasConversion<string>();
            e.HasIndex(x => x.SupplierId);
            e.HasIndex(x => x.BranchId);
            e.HasIndex(x => x.Status);
            e.HasIndex(x => x.SupplierInvoiceId);
            // FIN-002-style: same supplier + note number is unique
            e.HasIndex(x => new { x.SupplierId, x.NoteNumber }).IsUnique();
            e.HasQueryFilter(x =>
                _branchScope.IsSystem ||
                _branchScope.IsCompanyWide ||
                (_branchScope.BranchIds.Count > 0 && _branchScope.BranchIds.Contains(x.BranchId)));
        });

        modelBuilder.Entity<CreditNoteLine>(e =>
        {
            e.ToTable("CreditNoteLine");
            e.HasKey(x => x.Id);
            e.Property(x => x.Qty).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.UnitPrice).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.Discount).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.Tax).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.LineTotal).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => x.CreditNoteId);
            e.HasOne<CreditNote>()
                .WithMany(x => x.Lines)
                .HasForeignKey(x => x.CreditNoteId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SupplierPayment>(e =>
        {
            e.ToTable("SupplierPayment", t =>
            {
                t.HasCheckConstraint("CK_SupplierPayment_Status_Valid",
                    "[Status] IN ('Recorded', 'PartiallyAllocated', 'FullyAllocated', 'Reversed')");
                t.HasCheckConstraint("CK_SupplierPayment_Method_Valid",
                    "[Method] IN ('Cash', 'Check', 'Transfer')");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Method).HasMaxLength(50).IsRequired();
            e.Property(x => x.Reference).HasMaxLength(100).IsRequired();
            e.Property(x => x.Amount).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.UnallocatedAmount).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.IdempotencyKey).HasMaxLength(200).IsRequired();
            e.Property(x => x.ReversedBy).HasMaxLength(200);
            e.Property(x => x.ReversalReason).HasMaxLength(1000);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.Property(x => x.Status).HasMaxLength(20).IsRequired()
                .HasConversion<string>();
            e.HasIndex(x => x.SupplierId);
            e.HasIndex(x => x.RecordingBranchId);
            e.HasIndex(x => x.Status);
            e.HasIndex(x => x.IdempotencyKey).IsUnique();
            e.HasQueryFilter(x =>
                _branchScope.IsSystem ||
                _branchScope.IsCompanyWide ||
                (_branchScope.BranchIds.Count > 0 && _branchScope.BranchIds.Contains(x.RecordingBranchId)));
        });

        modelBuilder.Entity<SupplierPaymentAllocation>(e =>
        {
            e.ToTable("SupplierPaymentAllocation");
            e.HasKey(x => x.Id);
            e.Property(x => x.Amount).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => x.PaymentId);
            e.HasIndex(x => x.SupplierInvoiceId);
            e.HasOne<SupplierPayment>()
                .WithMany(x => x.Allocations)
                .HasForeignKey(x => x.PaymentId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasOne<SupplierInvoice>()
                .WithMany()
                .HasForeignKey(x => x.SupplierInvoiceId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SupplierPaymentReversal>(e =>
        {
            e.ToTable("SupplierPaymentReversal");
            e.HasKey(x => x.Id);
            e.Property(x => x.ReversalReason).HasMaxLength(1000).IsRequired();
            e.Property(x => x.ReversedBy).HasMaxLength(200).IsRequired();
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => x.OriginalPaymentId);
            e.HasOne<SupplierPayment>()
                .WithMany()
                .HasForeignKey(x => x.OriginalPaymentId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CustomerPayment>(e =>
        {
            e.ToTable("CustomerPayment", t =>
            {
                t.HasCheckConstraint("CK_CustomerPayment_Status_Valid",
                    "[Status] IN ('Recorded', 'Reversed')");
                t.HasCheckConstraint("CK_CustomerPayment_Method_Valid",
                    "[Method] IN ('Cash', 'Check', 'Transfer')");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Method).HasMaxLength(50).IsRequired();
            e.Property(x => x.Reference).HasMaxLength(100).IsRequired();
            e.Property(x => x.Amount).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.UnallocatedAmount).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.IdempotencyKey).HasMaxLength(200).IsRequired();
            e.Property(x => x.ReversedBy).HasMaxLength(200);
            e.Property(x => x.ReversalReason).HasMaxLength(1000);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.Property(x => x.Status).HasMaxLength(20).IsRequired()
                .HasConversion<string>();
            e.HasIndex(x => x.CustomerId);
            e.HasIndex(x => x.RecordingBranchId);
            e.HasIndex(x => x.Status);
            e.HasIndex(x => x.IdempotencyKey).IsUnique();
            e.HasQueryFilter(x =>
                _branchScope.IsSystem ||
                _branchScope.IsCompanyWide ||
                (_branchScope.BranchIds.Count > 0 && _branchScope.BranchIds.Contains(x.RecordingBranchId)));
        });

        modelBuilder.Entity<CustomerPaymentReversal>(e =>
        {
            e.ToTable("CustomerPaymentReversal");
            e.HasKey(x => x.Id);
            e.Property(x => x.ReversalReason).HasMaxLength(1000).IsRequired();
            e.Property(x => x.ReversedBy).HasMaxLength(200).IsRequired();
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => x.OriginalPaymentId);
            e.HasOne<CustomerPayment>()
                .WithMany()
                .HasForeignKey(x => x.OriginalPaymentId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CustomerPaymentAllocation>(e =>
        {
            e.ToTable("CustomerPaymentAllocation");
            e.HasKey(x => x.Id);
            e.Property(x => x.Amount).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => x.PaymentId);
            e.HasIndex(x => x.CustomerInvoiceId);
            e.HasOne<CustomerPayment>()
                .WithMany(x => x.Allocations)
                .HasForeignKey(x => x.PaymentId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasOne<CustomerInvoice>()
                .WithMany()
                .HasForeignKey(x => x.CustomerInvoiceId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CustomerCreditNote>(e =>
        {
            e.ToTable("CustomerCreditNote", t =>
            {
                t.HasCheckConstraint("CK_CustomerCreditNote_Status_Valid",
                    "[Status] IN ('Draft', 'Issued', 'Applied', 'Voided')");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.NoteNumber).HasMaxLength(100).IsRequired();
            e.Property(x => x.Amount).HasColumnType("decimal(18,4)").IsRequired();
            e.Property(x => x.Reason).HasMaxLength(1000).IsRequired();
            e.Property(x => x.RowVersion).IsRowVersion();
            e.Property(x => x.Status).HasMaxLength(20).IsRequired()
                .HasConversion<string>();
            e.HasIndex(x => x.CustomerId);
            e.HasIndex(x => x.CustomerInvoiceId);
            e.HasIndex(x => x.BranchId);
            e.HasIndex(x => x.Status);
            // FIN-002-style: same customer + note number is unique
            e.HasIndex(x => new { x.CustomerId, x.NoteNumber }).IsUnique();
            e.HasOne<CustomerInvoice>()
                .WithMany()
                .HasForeignKey(x => x.CustomerInvoiceId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasQueryFilter(x =>
                _branchScope.IsSystem ||
                _branchScope.IsCompanyWide ||
                (_branchScope.BranchIds.Count > 0 && _branchScope.BranchIds.Contains(x.BranchId)));
        });

        modelBuilder.Entity<SupplierReturnExpectation>(e =>
        {
            e.ToTable("SupplierReturnExpectation", t =>
            {
                t.HasCheckConstraint("CK_SupplierReturnExpectation_Status_Valid",
                    "[Status] IN ('Expected', 'Noted')");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.CorrelationId).HasMaxLength(200);
            e.Property(x => x.Status).HasMaxLength(20).IsRequired()
                .HasConversion<string>();
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => x.BranchId);
            e.HasIndex(x => x.Status);
            // INB-042: exactly one expectation per supplier return (idempotent).
            e.HasIndex(x => x.SupplierReturnId).IsUnique();
            e.HasQueryFilter(x =>
                _branchScope.IsSystem ||
                _branchScope.IsCompanyWide ||
                (_branchScope.BranchIds.Count > 0 && _branchScope.BranchIds.Contains(x.BranchId)));
        });

        modelBuilder.Entity<CustomerCreditExposure>(e =>
        {
            e.ToTable("CustomerCreditExposure");
            e.HasKey(x => x.Id);
            e.Property(x => x.OutstandingInvoices).HasColumnType("decimal(18,2)").IsRequired();
            e.Property(x => x.OverdueAmount).HasColumnType("decimal(18,2)").IsRequired();
            e.Property(x => x.OpenOrderExposure).HasColumnType("decimal(18,2)").IsRequired();
            e.Property(x => x.CreditLimit).HasColumnType("decimal(18,2)").IsRequired();
            e.Property(x => x.Version).IsConcurrencyToken();
            e.Property(x => x.RowVersion).IsRowVersion();
            // MOD-11: one authoritative exposure row per customer.
            e.HasIndex(x => x.CustomerId).IsUnique();
        });

        modelBuilder.Entity<CreditReservation>(e =>
        {
            e.ToTable("CreditReservation");
            e.HasKey(x => x.Id);
            e.Property(x => x.ReservedAmount).HasColumnType("decimal(18,2)").IsRequired();
            e.Property(x => x.ReleasedAmount).HasColumnType("decimal(18,2)").IsRequired();
            e.Property(x => x.CorrelationId).HasMaxLength(200);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => x.CustomerId);
            // MOD-12/14: one reservation per (customer, sales order).
            e.HasIndex(x => new { x.CustomerId, x.SalesOrderId }).IsUnique();
        });
    }
}
