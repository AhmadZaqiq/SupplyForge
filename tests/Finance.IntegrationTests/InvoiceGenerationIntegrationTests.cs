using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Notifications;
using SupplyForge.Shared.Outbox;

namespace SupplyForge.Finance.IntegrationTests;

/// <summary>
/// Integration tests for Finance invoice generation (B1: FIN-027…039, FIN-029a).
/// Uses a throwaway SQL Server database per test class — the shared development
/// database is never modified. Requirement IDs are included in every test name
/// (NFR-051).
/// </summary>
public sealed class InvoiceGenerationIntegrationTests : IAsyncLifetime
{
    private readonly string _dbName;
    private FinanceDbContext _db = null!;
    private InvoiceGenerationService _service = null!;

    public InvoiceGenerationIntegrationTests()
    {
        _dbName = ThrowawayDatabase.NewName("Finance");
    }

    public async Task InitializeAsync()
    {
        await ThrowawayDatabase.CreateAsync(_dbName);
        _db = new FinanceDbContext(ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());
        await _db.Database.MigrateAsync();

        _service = new InvoiceGenerationService(
            _db,
            new IntegrationFakeCurrentUser(Guid.NewGuid()),
            new IntegrationFakePermissionResolver(),
            new IntegrationFakeCorrelationIdProvider(),
            new IntegrationFakeIdempotencyStore(),
            new IntegrationFakeOutbox(),
            new IntegrationFakeSessionFactory(),
            new IntegrationFakeBranchGuard(Guid.NewGuid()),
            new IntegrationFakeAuditWriter());
    }

    public async Task DisposeAsync()
    {
        if (_db != null)
        {
            await _db.DisposeAsync();
        }
        await ThrowawayDatabase.DropAsync(_dbName);
    }

    [Fact]
    public async Task FIN_027_Integration_CreateFromDispatch_CreatesNotStartedRow()
    {
        var branchId = Guid.NewGuid();
        var service = new InvoiceGenerationService(
            _db,
            new IntegrationFakeCurrentUser(Guid.NewGuid()),
            new IntegrationFakePermissionResolver(),
            new IntegrationFakeCorrelationIdProvider(),
            new IntegrationFakeIdempotencyStore(),
            new IntegrationFakeOutbox(),
            new IntegrationFakeSessionFactory(),
            new IntegrationFakeBranchGuard(branchId),
            new IntegrationFakeAuditWriter());

        var id = await service.CreateFromDispatchAsync(
            Guid.NewGuid(), Guid.NewGuid(), branchId, Guid.NewGuid());

        var gen = await _db.InvoiceGenerations.FirstAsync(g => g.Id == id);
        Assert.Equal(InvoiceGenerationStatus.NotStarted, gen.Status);
        Assert.Equal(branchId, gen.BranchId);
        Assert.Null(gen.CustomerInvoiceId);
    }

    [Fact]
    public async Task FIN_027_Integration_ProcessGeneration_NotStartedToSucceeded()
    {
        var branchId = Guid.NewGuid();
        var service = new InvoiceGenerationService(
            _db,
            new IntegrationFakeCurrentUser(Guid.NewGuid()),
            new IntegrationFakePermissionResolver(),
            new IntegrationFakeCorrelationIdProvider(),
            new IntegrationFakeIdempotencyStore(),
            new IntegrationFakeOutbox(),
            new IntegrationFakeSessionFactory(),
            new IntegrationFakeBranchGuard(branchId),
            new IntegrationFakeAuditWriter());

        var genId = await service.CreateFromDispatchAsync(
            Guid.NewGuid(), Guid.NewGuid(), branchId, Guid.NewGuid());

        await service.ProcessGenerationAsync(genId);

        var gen = await _db.InvoiceGenerations.FirstAsync(g => g.Id == genId);
        Assert.Equal(InvoiceGenerationStatus.Succeeded, gen.Status);
    }

    [Fact]
    public async Task FIN_028_Integration_UniqueDispatchId_Constraint()
    {
        var branchId = Guid.NewGuid();
        var service = new InvoiceGenerationService(
            _db,
            new IntegrationFakeCurrentUser(Guid.NewGuid()),
            new IntegrationFakePermissionResolver(),
            new IntegrationFakeCorrelationIdProvider(),
            new IntegrationFakeIdempotencyStore(),
            new IntegrationFakeOutbox(),
            new IntegrationFakeSessionFactory(),
            new IntegrationFakeBranchGuard(branchId),
            new IntegrationFakeAuditWriter());

        var dispatchId = Guid.NewGuid();
        var soId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var id1 = await service.CreateFromDispatchAsync(
            dispatchId, soId, branchId, customerId);
        var id2 = await service.CreateFromDispatchAsync(
            dispatchId, soId, branchId, customerId);

        Assert.Equal(id1, id2);

        int count = await _db.InvoiceGenerations.CountAsync(g => g.DispatchId == dispatchId);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task FIN_029a_Integration_SkipGeneration_SetsSkippedWithReason()
    {
        var branchId = Guid.NewGuid();
        var service = new InvoiceGenerationService(
            _db,
            new IntegrationFakeCurrentUser(Guid.NewGuid()),
            new IntegrationFakePermissionResolver(),
            new IntegrationFakeCorrelationIdProvider(),
            new IntegrationFakeIdempotencyStore(),
            new IntegrationFakeOutbox(),
            new IntegrationFakeSessionFactory(),
            new IntegrationFakeBranchGuard(branchId),
            new IntegrationFakeAuditWriter());

        var dispatchId = Guid.NewGuid();
        await service.CreateFromDispatchAsync(
            dispatchId, Guid.NewGuid(), branchId, Guid.NewGuid());

        await service.SkipGenerationAsync(
            dispatchId, "non_billable", "Customer is tax-exempt per contract");

        var gen = await _db.InvoiceGenerations.FirstAsync(g => g.DispatchId == dispatchId);
        Assert.Equal(InvoiceGenerationStatus.Skipped, gen.Status);
        Assert.Equal("non_billable", gen.SkipReason);
        Assert.Equal("Customer is tax-exempt per contract", gen.SkipComment);
    }

    #region FIN-037: Monitoring queue

    [Fact]
    public async Task FIN_037_Integration_GetMonitoringQueue_ReturnsPendingOlderThanThreshold()
    {
        var branchId = Guid.NewGuid();
        var oldPending = new InvoiceGeneration
        {
            Id = Guid.NewGuid(),
            DispatchId = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = branchId,
            CustomerId = Guid.NewGuid(),
            Status = InvoiceGenerationStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
            UpdatedAt = DateTimeOffset.UtcNow.AddHours(-25),
            RowVersion = new byte[8],
        };
        var recentPending = new InvoiceGeneration
        {
            Id = Guid.NewGuid(),
            DispatchId = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = branchId,
            CustomerId = Guid.NewGuid(),
            Status = InvoiceGenerationStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
            UpdatedAt = DateTimeOffset.UtcNow.AddHours(-1),
            RowVersion = new byte[8],
        };
        _db.InvoiceGenerations.AddRange(oldPending, recentPending);
        await _db.SaveChangesAsync();

        var service = new InvoiceGenerationQueryService(_db);
        var result = await service.GetMonitoringQueueAsync(
            DateTimeOffset.UtcNow.AddHours(-23));

        Assert.Single(result);
        Assert.Equal(InvoiceGenerationStatus.Pending.ToString(), result[0].Status);
        Assert.Equal(oldPending.DispatchId, result[0].DispatchId);
    }

    [Fact]
    public async Task FIN_037_Integration_GetMonitoringQueue_ReturnsSkippedAnyAge()
    {
        var branchId = Guid.NewGuid();
        var recentSkipped = new InvoiceGeneration
        {
            Id = Guid.NewGuid(),
            DispatchId = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = branchId,
            CustomerId = Guid.NewGuid(),
            Status = InvoiceGenerationStatus.Skipped,
            SkipReason = "non_billable",
            SkipComment = "Tax-exempt customer",
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
            UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            RowVersion = new byte[8],
        };
        _db.InvoiceGenerations.Add(recentSkipped);
        await _db.SaveChangesAsync();

        var service = new InvoiceGenerationQueryService(_db);
        var result = await service.GetMonitoringQueueAsync(
            DateTimeOffset.UtcNow.AddHours(-23));

        Assert.Single(result);
        Assert.Equal(InvoiceGenerationStatus.Skipped.ToString(), result[0].Status);
        Assert.Equal("non_billable", result[0].SkipReason);
    }

    [Fact]
    public async Task FIN_037_Integration_GetMonitoringQueue_ExcludesSucceededAndNotStarted()
    {
        var branchId = Guid.NewGuid();
        _db.InvoiceGenerations.AddRange(
            new InvoiceGeneration
            {
                Id = Guid.NewGuid(),
                DispatchId = Guid.NewGuid(),
                SalesOrderId = Guid.NewGuid(),
                BranchId = branchId,
                CustomerId = Guid.NewGuid(),
                Status = InvoiceGenerationStatus.Succeeded,
                CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
                UpdatedAt = DateTimeOffset.UtcNow.AddHours(-25),
                RowVersion = new byte[8],
            },
            new InvoiceGeneration
            {
                Id = Guid.NewGuid(),
                DispatchId = Guid.NewGuid(),
                SalesOrderId = Guid.NewGuid(),
                BranchId = branchId,
                CustomerId = Guid.NewGuid(),
                Status = InvoiceGenerationStatus.NotStarted,
                CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
                UpdatedAt = DateTimeOffset.UtcNow.AddHours(-25),
                RowVersion = new byte[8],
            });
        await _db.SaveChangesAsync();

        var service = new InvoiceGenerationQueryService(_db);
        var result = await service.GetMonitoringQueueAsync(
            DateTimeOffset.UtcNow.AddHours(-23));

        Assert.Empty(result);
    }

    #endregion

    #region FIN-039: Reconciliation query

    [Fact]
    public async Task FIN_039_Integration_Reconcile_ReturnsPendingAsMismatch()
    {
        var branchId = Guid.NewGuid();
        var pending = new InvoiceGeneration
        {
            Id = Guid.NewGuid(),
            DispatchId = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = branchId,
            CustomerId = Guid.NewGuid(),
            Status = InvoiceGenerationStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
            UpdatedAt = DateTimeOffset.UtcNow.AddHours(-5),
            RowVersion = new byte[8],
        };
        _db.InvoiceGenerations.Add(pending);
        await _db.SaveChangesAsync();

        var service = new InvoiceReconciliationQueryService(_db);
        var report = await service.ReconcileAsync(
            DateTimeOffset.UtcNow.AddHours(-24),
            DateTimeOffset.UtcNow.AddHours(1));

        Assert.Equal(1, report.TotalChecked);
        Assert.Equal(1, report.MismatchCount);
        Assert.Equal(1, report.PendingCount);
        Assert.Single(report.Mismatches);
        Assert.Equal("Pending", report.Mismatches[0].Status);
        Assert.Equal("High", report.Mismatches[0].Severity);
        Assert.Equal(pending.DispatchId, report.Mismatches[0].DispatchId);
    }

    [Fact]
    public async Task FIN_039_Integration_Reconcile_ReturnsFailedAsMismatch()
    {
        var branchId = Guid.NewGuid();
        var failed = new InvoiceGeneration
        {
            Id = Guid.NewGuid(),
            DispatchId = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = branchId,
            CustomerId = Guid.NewGuid(),
            Status = InvoiceGenerationStatus.Failed,
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
            UpdatedAt = DateTimeOffset.UtcNow.AddHours(-5),
            RowVersion = new byte[8],
        };
        _db.InvoiceGenerations.Add(failed);
        await _db.SaveChangesAsync();

        var service = new InvoiceReconciliationQueryService(_db);
        var report = await service.ReconcileAsync(
            DateTimeOffset.UtcNow.AddHours(-24),
            DateTimeOffset.UtcNow.AddHours(1));

        Assert.Equal(1, report.TotalChecked);
        Assert.Equal(1, report.MismatchCount);
        Assert.Equal(1, report.FailedCount);
        Assert.Single(report.Mismatches);
        Assert.Equal("Failed", report.Mismatches[0].Status);
        Assert.Equal("High", report.Mismatches[0].Severity);
    }

    [Fact]
    public async Task FIN_039_Integration_Reconcile_ExcludesSucceededAndSkippedWithReason()
    {
        var branchId = Guid.NewGuid();
        _db.InvoiceGenerations.AddRange(
            new InvoiceGeneration
            {
                Id = Guid.NewGuid(),
                DispatchId = Guid.NewGuid(),
                SalesOrderId = Guid.NewGuid(),
                BranchId = branchId,
                CustomerId = Guid.NewGuid(),
                Status = InvoiceGenerationStatus.Succeeded,
                CustomerInvoiceId = Guid.NewGuid(),
                CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
                UpdatedAt = DateTimeOffset.UtcNow.AddHours(-5),
                RowVersion = new byte[8],
            },
            new InvoiceGeneration
            {
                Id = Guid.NewGuid(),
                DispatchId = Guid.NewGuid(),
                SalesOrderId = Guid.NewGuid(),
                BranchId = branchId,
                CustomerId = Guid.NewGuid(),
                Status = InvoiceGenerationStatus.Skipped,
                SkipReason = "non_billable",
                SkipComment = "Tax-exempt customer",
                CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
                UpdatedAt = DateTimeOffset.UtcNow.AddHours(-5),
                RowVersion = new byte[8],
            });
        await _db.SaveChangesAsync();

        var service = new InvoiceReconciliationQueryService(_db);
        var report = await service.ReconcileAsync(
            DateTimeOffset.UtcNow.AddHours(-24),
            DateTimeOffset.UtcNow.AddHours(1));

        Assert.Equal(2, report.TotalChecked);
        Assert.Equal(0, report.MismatchCount);
        Assert.Empty(report.Mismatches);
    }

    [Fact]
    public async Task FIN_039_Integration_Reconcile_EmptyWhenNoMatches()
    {
        var service = new InvoiceReconciliationQueryService(_db);
        var report = await service.ReconcileAsync(
            DateTimeOffset.UtcNow.AddHours(-24),
            DateTimeOffset.UtcNow.AddHours(1));

        Assert.Equal(0, report.TotalChecked);
        Assert.Equal(0, report.MismatchCount);
        Assert.Empty(report.Mismatches);
    }

    #endregion

    #region FIN-039: Reconciliation job service

    [Fact]
    public async Task FIN_039_Job_Integration_RunAsync_CreatesReportRow_WhenNoMismatches()
    {
        var branchId = Guid.NewGuid();
        _db.InvoiceGenerations.Add(new InvoiceGeneration
        {
            Id = Guid.NewGuid(),
            DispatchId = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = branchId,
            CustomerId = Guid.NewGuid(),
            Status = InvoiceGenerationStatus.Succeeded,
            CustomerInvoiceId = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
            UpdatedAt = DateTimeOffset.UtcNow.AddHours(-1),
            RowVersion = new byte[8],
        });
        await _db.SaveChangesAsync();

        var service = new ReconciliationJobService(_db, new InvoiceReconciliationQueryService(_db));
        int mismatchCount = await service.RunAsync();

        Assert.Equal(0, mismatchCount);
        var report = await _db.ReconciliationReports.SingleAsync();
        Assert.Equal(1, report.TotalChecked);
        Assert.Equal(0, report.MismatchCount);
        Assert.Empty(await _db.ReconciliationMismatches.ToListAsync());
    }

    [Fact]
    public async Task FIN_039_Job_Integration_RunAsync_CreatesReportAndMismatchRows()
    {
        var branchId = Guid.NewGuid();
        var pendingDispatch = Guid.NewGuid();
        var failedDispatch = Guid.NewGuid();
        _db.InvoiceGenerations.AddRange(
            new InvoiceGeneration
            {
                Id = Guid.NewGuid(),
                DispatchId = pendingDispatch,
                SalesOrderId = Guid.NewGuid(),
                BranchId = branchId,
                CustomerId = Guid.NewGuid(),
                Status = InvoiceGenerationStatus.Pending,
                CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
                UpdatedAt = DateTimeOffset.UtcNow.AddHours(-5),
                RowVersion = new byte[8],
            },
            new InvoiceGeneration
            {
                Id = Guid.NewGuid(),
                DispatchId = failedDispatch,
                SalesOrderId = Guid.NewGuid(),
                BranchId = branchId,
                CustomerId = Guid.NewGuid(),
                Status = InvoiceGenerationStatus.Failed,
                CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
                UpdatedAt = DateTimeOffset.UtcNow.AddHours(-3),
                RowVersion = new byte[8],
            });
        await _db.SaveChangesAsync();

        var service = new ReconciliationJobService(_db, new InvoiceReconciliationQueryService(_db));
        int mismatchCount = await service.RunAsync();

        Assert.Equal(2, mismatchCount);
        var report = await _db.ReconciliationReports.SingleAsync();
        Assert.Equal(2, report.TotalChecked);
        Assert.Equal(2, report.MismatchCount);
        Assert.Equal(1, report.PendingCount);
        Assert.Equal(1, report.FailedCount);

        var mismatches = await _db.ReconciliationMismatches
            .OrderBy(m => m.Status)
            .ToListAsync();
        Assert.Equal(2, mismatches.Count);
        Assert.Equal("Failed", mismatches[0].Status);
        Assert.Equal("Pending", mismatches[1].Status);
        Assert.All(mismatches, m => Assert.Equal(report.Id, m.ReportId));
        Assert.All(mismatches, m => Assert.Equal(branchId, m.BranchId));
    }

    #endregion

    #region FIN-001/002: Supplier invoice (B2)

    [Fact]
    public async Task FIN_001_Integration_SupplierInvoice_CanCreateAndSave()
    {
        var branchId = Guid.NewGuid();
        var invoice = new SupplierInvoice
        {
            Id = Guid.NewGuid(),
            SupplierId = Guid.NewGuid(),
            InvoiceNumber = "SUP-INV-001",
            InvoiceDate = DateTimeOffset.UtcNow,
            DueDate = DateTimeOffset.UtcNow.AddDays(30),
            TaxAmount = 10.00m,
            TotalAmount = 100.00m,
            BranchId = branchId,
            Status = SupplierInvoiceStatus.Draft,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        };
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var saved = await _db.SupplierInvoices.SingleAsync();
        Assert.Equal(invoice.Id, saved.Id);
        Assert.Equal(invoice.SupplierId, saved.SupplierId);
        Assert.Equal(invoice.InvoiceNumber, saved.InvoiceNumber);
        Assert.Equal(SupplierInvoiceStatus.Draft, saved.Status);
    }

    [Fact]
    public async Task FIN_001_Integration_SupplierInvoice_CanTransitionThroughStatuses()
    {
        var branchId = Guid.NewGuid();
        _db.SupplierInvoices.Add(new SupplierInvoice
        {
            Id = Guid.NewGuid(),
            SupplierId = Guid.NewGuid(),
            InvoiceNumber = "SUP-INV-002",
            InvoiceDate = DateTimeOffset.UtcNow,
            DueDate = DateTimeOffset.UtcNow.AddDays(30),
            TaxAmount = 5.00m,
            TotalAmount = 50.00m,
            BranchId = branchId,
            Status = SupplierInvoiceStatus.Draft,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        });
        await _db.SaveChangesAsync();

        var invoice = await _db.SupplierInvoices.SingleAsync();
        invoice.Status = SupplierInvoiceStatus.Matched;
        await _db.SaveChangesAsync();

        var updated = await _db.SupplierInvoices.SingleAsync();
        Assert.Equal(SupplierInvoiceStatus.Matched, updated.Status);

        updated.Status = SupplierInvoiceStatus.Approved;
        await _db.SaveChangesAsync();

        var approved = await _db.SupplierInvoices.SingleAsync();
        Assert.Equal(SupplierInvoiceStatus.Approved, approved.Status);

        approved.Status = SupplierInvoiceStatus.Paid;
        await _db.SaveChangesAsync();

        var paid = await _db.SupplierInvoices.SingleAsync();
        Assert.Equal(SupplierInvoiceStatus.Paid, paid.Status);
    }

    [Fact]
    public async Task FIN_002_Integration_SupplierInvoice_UniquePerSupplier_RejectsDuplicate()
    {
        var supplierId = Guid.NewGuid();
        _db.SupplierInvoices.Add(new SupplierInvoice
        {
            Id = Guid.NewGuid(),
            SupplierId = supplierId,
            InvoiceNumber = "SUP-DUP",
            InvoiceDate = DateTimeOffset.UtcNow,
            DueDate = DateTimeOffset.UtcNow.AddDays(30),
            TaxAmount = 5.00m,
            TotalAmount = 50.00m,
            BranchId = Guid.NewGuid(),
            Status = SupplierInvoiceStatus.Draft,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        });
        await _db.SaveChangesAsync();

        _db.SupplierInvoices.Add(new SupplierInvoice
        {
            Id = Guid.NewGuid(),
            SupplierId = supplierId,
            InvoiceNumber = "SUP-DUP",
            InvoiceDate = DateTimeOffset.UtcNow,
            DueDate = DateTimeOffset.UtcNow.AddDays(30),
            TaxAmount = 5.00m,
            TotalAmount = 50.00m,
            BranchId = Guid.NewGuid(),
            Status = SupplierInvoiceStatus.Draft,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => _db.SaveChangesAsync());
    }

    [Fact]
    public async Task FIN_002_Integration_SupplierInvoice_AllowsSameNumberDifferentSupplier()
    {
        _db.SupplierInvoices.AddRange(
            new SupplierInvoice
            {
                Id = Guid.NewGuid(),
                SupplierId = Guid.NewGuid(),
                InvoiceNumber = "SUP-SAME",
                InvoiceDate = DateTimeOffset.UtcNow,
                DueDate = DateTimeOffset.UtcNow.AddDays(30),
                TaxAmount = 5.00m,
                TotalAmount = 50.00m,
                BranchId = Guid.NewGuid(),
                Status = SupplierInvoiceStatus.Draft,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                RowVersion = new byte[8],
            },
            new SupplierInvoice
            {
                Id = Guid.NewGuid(),
                SupplierId = Guid.NewGuid(),
                InvoiceNumber = "SUP-SAME",
                InvoiceDate = DateTimeOffset.UtcNow,
                DueDate = DateTimeOffset.UtcNow.AddDays(30),
                TaxAmount = 5.00m,
                TotalAmount = 50.00m,
                BranchId = Guid.NewGuid(),
                Status = SupplierInvoiceStatus.Draft,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                RowVersion = new byte[8],
            });
        await _db.SaveChangesAsync();

        Assert.Equal(2, await _db.SupplierInvoices.CountAsync(i => i.InvoiceNumber == "SUP-SAME"));
    }

    #endregion

    #region Fakes

    private sealed class IntegrationFakeCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserId => userId;
        public bool IsAuthenticated => true;
    }

    private sealed class IntegrationFakeCorrelationIdProvider : ICorrelationIdProvider
    {
        public string? GetCorrelationId() => null;
    }

    private sealed class IntegrationFakeBranchGuard(Guid accessibleBranchId) : IBranchGuard
    {
        public bool CanAccessAllBranches => false;
        public bool CanAccess(Guid branchId) => branchId == accessibleBranchId;
        public void RequireAccess(Guid branchId)
        {
            if (!CanAccess(branchId))
                throw new InvalidOperationException($"Branch {branchId} is not accessible.");
        }
        public bool TryRequireAccess(Guid branchId) => CanAccess(branchId);
    }

    private sealed class IntegrationFakePermissionResolver : IPermissionResolver
    {
        public bool GrantAll { get; set; } = true;
        public Task<bool> HasPermissionAsync(
            Guid userId, string permissionCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(GrantAll);
    }

    private sealed class IntegrationFakeIdempotencyStore : IIdempotencyStore
    {
        private readonly Dictionary<string, (string Hash, string Status)> _rows = new();

        public Task<IdempotencyClaimResult> TryClaimAsync(
            string key, string payloadHash, CancellationToken cancellationToken = default)
        {
            if (_rows.TryGetValue(key, out var existing))
            {
                if (existing.Hash != payloadHash)
                {
                    return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.PayloadMismatch));
                }
                return Task.FromResult(new IdempotencyClaimResult(
                    existing.Status == "Completed" ? IdempotencyClaimStatus.AlreadyCompleted : IdempotencyClaimStatus.InProgress));
            }

            _rows[key] = (payloadHash, "InProgress");
            return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.Claimed));
        }

        public Task CompleteAsync(string key, string? responseReference, CancellationToken cancellationToken = default)
        {
            _rows[key] = (_rows[key].Hash, "Completed");
            return Task.CompletedTask;
        }

        public Task ReleaseAsync(string key, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class IntegrationFakeOutbox : IOutbox
    {
        public Task EnqueueAsync(
            string eventType, string payloadJson, int version,
            string? correlationId, Guid? causationId = null,
            string? branchId = null,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class IntegrationFakeSessionFactory : IDbSessionFactory
    {
        public Task<IDbSession> BeginAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IDbSession>(new IntegrationFakeSession());

        private sealed class IntegrationFakeSession : IDbSession
        {
            public bool IsCompleted => false;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            public Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task RollbackAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        }
    }

    private sealed class IntegrationFakeAuditWriter : IAuditWriter
    {
        public Task WriteAsync(
            string actorType, string? actorId, string action, string? entityType,
            string? entityId, string? branchId, string? detailsJson,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    #endregion
}
