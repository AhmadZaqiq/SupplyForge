using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Contracts.Credit;
using SupplyForge.Finance.Contracts.InvoiceGeneration;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.MasterData.Contracts.Customer;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Notifications;
using SupplyForge.Shared.Outbox;
using SupplyForge.Shared.Sequencing;

namespace SupplyForge.Finance.UnitTests;

/// <summary>
/// Unit tests for InvoiceGenerationService (B1: FIN-027…039, FIN-029a).
/// Uses the EF InMemory provider. Requirement IDs are included in every
/// test name (NFR-051).
/// </summary>
public sealed class InvoiceGenerationServiceTests
{
    private static FinanceDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<FinanceDbContext>()
            .UseInMemoryDatabase($"finance-{Guid.NewGuid():N}")
            .Options;
        return new FinanceDbContext(options, SystemBranchScope.Create());
    }

    private static InvoiceGenerationService BuildService(
        FinanceDbContext db,
        FakeNotificationStore notificationStore,
        FakeBranchGuard branchGuard,
        FakePermissionResolver? permissionResolver = null,
        FakeAuditWriter? auditWriter = null,
        FakeDocumentSequences? documentSequences = null,
        FakeReleaseCredit? releaseCredit = null,
        FakeCustomerQuery? customerQuery = null)
    {
        return new InvoiceGenerationService(
            db,
            new FakeCurrentUser(Guid.NewGuid()),
            permissionResolver ?? new FakePermissionResolver(),
            new FakeCorrelationIdProvider(),
            new FakeIdempotencyStore(),
            new FakeOutbox(),
            new FakeSessionFactory(),
            branchGuard,
            auditWriter ?? new FakeAuditWriter(),
            documentSequences,
            releaseCredit,
            customerQuery);
    }

    #region FIN-027: Invoice generation status machine

    [Fact]
    public async Task FIN_027_CreateFromDispatch_CreatesNotStartedRow()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId));

        var id = await service.CreateFromDispatchAsync(
            Guid.NewGuid(), Guid.NewGuid(), branchId, Guid.NewGuid());

        var gen = await db.InvoiceGenerations.FirstAsync(g => g.Id == id);
        Assert.Equal(InvoiceGenerationStatus.NotStarted, gen.Status);
        Assert.Equal(branchId, gen.BranchId);
        Assert.Null(gen.CustomerInvoiceId);
        Assert.Null(gen.SkipReason);
    }

    [Fact]
    public async Task FIN_027_ProcessGeneration_NotStartedToAwaitingInvoice()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId));

        var dispatchId = Guid.NewGuid();
        var genId = await service.CreateFromDispatchAsync(
            dispatchId, Guid.NewGuid(), branchId, Guid.NewGuid());

        await service.ProcessGenerationAsync(genId);

        var gen = await db.InvoiceGenerations.FirstAsync(g => g.Id == genId);
        Assert.Equal(InvoiceGenerationStatus.AwaitingInvoice, gen.Status);
        Assert.Null(gen.CustomerInvoiceId);
    }

    [Fact]
    public async Task FIN_027_ProcessGeneration_Idempotent_SameKey_Noop()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId));

        var genId = await service.CreateFromDispatchAsync(
            Guid.NewGuid(), Guid.NewGuid(), branchId, Guid.NewGuid());

        await service.ProcessGenerationAsync(genId);
        await service.ProcessGenerationAsync(genId); // same idempotency key → no-op

        var gen = await db.InvoiceGenerations.FirstAsync(g => g.Id == genId);
        Assert.Equal(InvoiceGenerationStatus.AwaitingInvoice, gen.Status);
        Assert.Null(gen.CustomerInvoiceId);
        int attempts = await db.InvoiceGenerationAttempts.CountAsync(a => a.InvoiceGenerationId == genId);
        Assert.Equal(1, attempts); // only one attempt recorded
        var attempt = await db.InvoiceGenerationAttempts.SingleAsync(a => a.InvoiceGenerationId == genId);
        Assert.Equal("Processed", attempt.Status); // not "Succeeded" — CustomerInvoice not linked
    }

    [Fact]
    public async Task FIN_027_ProcessGeneration_NotFound_Rejected()
    {
        await using var db = NewContext();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(Guid.NewGuid()));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ProcessGenerationAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task FIN_027_Process_AwaitingInvoice_AuditAction_IsNotSucceeded()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var auditWriter = new FakeAuditWriter();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId),
            auditWriter: auditWriter);

        var genId = await service.CreateFromDispatchAsync(
            Guid.NewGuid(), Guid.NewGuid(), branchId, Guid.NewGuid());

        await service.ProcessGenerationAsync(genId);

        var gen = await db.InvoiceGenerations.FirstAsync(g => g.Id == genId);
        Assert.Equal(InvoiceGenerationStatus.AwaitingInvoice, gen.Status);
        Assert.Contains("InvoiceGenerationAwaitingInvoice", auditWriter.Actions);
        Assert.DoesNotContain("InvoiceGenerationSucceeded", auditWriter.Actions);
    }

    [Fact]
    public void FIN_027_MarkSucceeded_WithoutInvoiceId_Rejected()
    {
        var generation = new InvoiceGeneration
        {
            Id = Guid.NewGuid(),
            DispatchId = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = Guid.NewGuid(),
            CustomerId = Guid.NewGuid(),
            Status = InvoiceGenerationStatus.AwaitingInvoice,
            CustomerInvoiceId = null,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

        var ex = Assert.Throws<InvalidOperationException>(() => generation.MarkSucceeded());

        Assert.Contains("CustomerInvoiceId", ex.Message);
        Assert.Equal(InvoiceGenerationStatus.AwaitingInvoice, generation.Status);
    }

    #endregion

    #region FIN-028: Idempotency — one row per DispatchId

    [Fact]
    public async Task FIN_028_CreateFromDispatch_Idempotent_SameDispatch()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId));

        var dispatchId = Guid.NewGuid();
        var soId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var id1 = await service.CreateFromDispatchAsync(
            dispatchId, soId, branchId, customerId);
        var id2 = await service.CreateFromDispatchAsync(
            dispatchId, soId, branchId, customerId);

        Assert.Equal(id1, id2);

        int count = await db.InvoiceGenerations.CountAsync(g => g.DispatchId == dispatchId);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task FIN_028_CreateFromDispatch_DifferentDispatch_DifferentRows()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId));

        var id1 = await service.CreateFromDispatchAsync(
            Guid.NewGuid(), Guid.NewGuid(), branchId, Guid.NewGuid());
        var id2 = await service.CreateFromDispatchAsync(
            Guid.NewGuid(), Guid.NewGuid(), branchId, Guid.NewGuid());

        Assert.NotEqual(id1, id2);
        Assert.Equal(2, await db.InvoiceGenerations.CountAsync());
    }

    #endregion

    #region FIN-029a: Skipped status

    [Fact]
    public async Task FIN_029a_SkipGeneration_SetsSkippedWithReason()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId));

        var dispatchId = Guid.NewGuid();
        await service.CreateFromDispatchAsync(
            dispatchId, Guid.NewGuid(), branchId, Guid.NewGuid());

        await service.SkipGenerationAsync(
            dispatchId, "non_billable", "Customer is tax-exempt per contract");

        var gen = await db.InvoiceGenerations.FirstAsync(g => g.DispatchId == dispatchId);
        Assert.Equal(InvoiceGenerationStatus.Skipped, gen.Status);
        Assert.Equal("non_billable", gen.SkipReason);
        Assert.Equal("Customer is tax-exempt per contract", gen.SkipComment);
    }

    [Fact]
    public async Task FIN_029a_SkipGeneration_EmptyReason_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId));

        var dispatchId = Guid.NewGuid();
        await service.CreateFromDispatchAsync(
            dispatchId, Guid.NewGuid(), branchId, Guid.NewGuid());

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.SkipGenerationAsync(dispatchId, "", "comment"));
    }

    [Fact]
    public async Task FIN_029a_SkipGeneration_EmptyComment_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId));

        var dispatchId = Guid.NewGuid();
        await service.CreateFromDispatchAsync(
            dispatchId, Guid.NewGuid(), branchId, Guid.NewGuid());

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.SkipGenerationAsync(dispatchId, "reason", ""));
    }

    [Fact]
    public async Task FIN_029a_SkipGeneration_Succeeded_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId),
            new FakePermissionResolver { GrantAll = true });

        var dispatchId = Guid.NewGuid();
        await service.CreateFromDispatchAsync(
            dispatchId, Guid.NewGuid(), branchId, Guid.NewGuid());

        var gen = await db.InvoiceGenerations.FirstAsync(g => g.DispatchId == dispatchId);
        gen.Status = InvoiceGenerationStatus.Succeeded;
        gen.CustomerInvoiceId = Guid.NewGuid();
        gen.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SkipGenerationAsync(dispatchId, "non_billable", "comment"));

        Assert.Contains("Cannot skip a Succeeded invoice generation", ex.Message);

        var unchanged = await db.InvoiceGenerations.FirstAsync(g => g.DispatchId == dispatchId);
        Assert.Equal(InvoiceGenerationStatus.Succeeded, unchanged.Status);
        Assert.NotNull(unchanged.CustomerInvoiceId);
        Assert.Null(unchanged.SkipReason);
        Assert.Null(unchanged.SkipComment);
    }

    [Fact]
    public async Task FIN_029a_SkipGeneration_FromAwaitingInvoice_Allowed()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId),
            new FakePermissionResolver { GrantAll = true });

        var dispatchId = Guid.NewGuid();
        var genId = await service.CreateFromDispatchAsync(
            dispatchId, Guid.NewGuid(), branchId, Guid.NewGuid());

        await service.ProcessGenerationAsync(genId);

        var gen = await db.InvoiceGenerations.FirstAsync(g => g.Id == genId);
        Assert.Equal(InvoiceGenerationStatus.AwaitingInvoice, gen.Status);

        await service.SkipGenerationAsync(dispatchId, "non_billable", "Tax-exempt customer");

        var skipped = await db.InvoiceGenerations.FirstAsync(g => g.DispatchId == dispatchId);
        Assert.Equal(InvoiceGenerationStatus.Skipped, skipped.Status);
        Assert.Equal("non_billable", skipped.SkipReason);
        Assert.Equal("Tax-exempt customer", skipped.SkipComment);
    }

    #endregion

    #region Branch guard (BRN-010)

    [Fact]
    public async Task FIN_027_CreateFromDispatch_BranchGuard_OutsideScope_Rejected()
    {
        await using var db = NewContext();
        var accessibleBranch = Guid.NewGuid();
        var inaccessibleBranch = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(),
            new FakeBranchGuard(accessibleBranch));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateFromDispatchAsync(
                Guid.NewGuid(), Guid.NewGuid(), inaccessibleBranch, Guid.NewGuid()));
    }

    #endregion

    #region FIN-038: Retry permission check

    [Fact]
    public async Task FIN_038_RetryGeneration_WithoutPermission_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var permissionResolver = new FakePermissionResolver { GrantAll = false };
        var service = new InvoiceGenerationService(
            db,
            new FakeCurrentUser(Guid.NewGuid()),
            permissionResolver,
            new FakeCorrelationIdProvider(),
            new FakeIdempotencyStore(),
            new FakeOutbox(),
            new FakeSessionFactory(),
            new FakeBranchGuard(branchId),
            new FakeAuditWriter());

        var dispatchId = Guid.NewGuid();
        await service.CreateFromDispatchAsync(
            dispatchId, Guid.NewGuid(), branchId, Guid.NewGuid());

        // First process to Failed state — directly manipulate for test
        var gen = await db.InvoiceGenerations.FirstAsync(g => g.DispatchId == dispatchId);
        gen.Status = InvoiceGenerationStatus.Failed;
        gen.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RetryGenerationAsync(dispatchId));
    }

    [Fact]
    public async Task FIN_038_RetryGeneration_WithPermission_ResultsInAwaitingInvoice()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(
            db, new FakeNotificationStore(), new FakeBranchGuard(branchId),
            new FakePermissionResolver { GrantAll = true });

        var dispatchId = Guid.NewGuid();
        await service.CreateFromDispatchAsync(
            dispatchId, Guid.NewGuid(), branchId, Guid.NewGuid());

        var gen = await db.InvoiceGenerations.FirstAsync(g => g.DispatchId == dispatchId);
        gen.Status = InvoiceGenerationStatus.Failed;
        gen.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();

        await service.RetryGenerationAsync(dispatchId);

        var retried = await db.InvoiceGenerations.FirstAsync(g => g.DispatchId == dispatchId);
        Assert.Equal(InvoiceGenerationStatus.AwaitingInvoice, retried.Status);
        Assert.Null(retried.CustomerInvoiceId);
    }

    #endregion

    #region FIN-029a: Skip permission check

    [Fact]
    public async Task FIN_029a_SkipGeneration_WithoutPermission_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var permissionResolver = new FakePermissionResolver { GrantAll = false };
        var service = new InvoiceGenerationService(
            db,
            new FakeCurrentUser(Guid.NewGuid()),
            permissionResolver,
            new FakeCorrelationIdProvider(),
            new FakeIdempotencyStore(),
            new FakeOutbox(),
            new FakeSessionFactory(),
            new FakeBranchGuard(branchId),
            new FakeAuditWriter());

        var dispatchId = Guid.NewGuid();
        await service.CreateFromDispatchAsync(
            dispatchId, Guid.NewGuid(), branchId, Guid.NewGuid());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SkipGenerationAsync(dispatchId, "non_billable", "comment"));
    }

    [Fact]
    public async Task FIN_029a_SkipGeneration_WithPermission_Succeeds()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(
            db, new FakeNotificationStore(), new FakeBranchGuard(branchId),
            new FakePermissionResolver { GrantAll = true });

        var dispatchId = Guid.NewGuid();
        await service.CreateFromDispatchAsync(
            dispatchId, Guid.NewGuid(), branchId, Guid.NewGuid());

        await service.SkipGenerationAsync(dispatchId, "non_billable", "Tax-exempt customer");

        var gen = await db.InvoiceGenerations.FirstAsync(g => g.DispatchId == dispatchId);
        Assert.Equal(InvoiceGenerationStatus.Skipped, gen.Status);
        Assert.Equal("non_billable", gen.SkipReason);
        Assert.Equal("Tax-exempt customer", gen.SkipComment);
    }

    #endregion

    #region FIN-020: Dispatch snapshot validation (INC2)

    private static DispatchLineSnapshot Snapshot(Guid? salesOrderLineId = null, decimal qty = 1m) =>
        new(salesOrderLineId ?? Guid.NewGuid(), Guid.NewGuid(), qty, 10m, 0m, 8m);

    [Fact]
    public async Task FIN_020_CreateFromDispatch_EmptySnapshot_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateFromDispatchAsync(
                Guid.NewGuid(), Guid.NewGuid(), branchId, Guid.NewGuid(),
                Array.Empty<DispatchLineSnapshot>()));

        Assert.Contains("FIN-020", ex.Message);
        Assert.False(await db.InvoiceGenerations.AnyAsync());
    }

    [Fact]
    public async Task FIN_020_CreateFromDispatch_DuplicateSnapshotLine_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId));
        var sharedLineId = Guid.NewGuid();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateFromDispatchAsync(
                Guid.NewGuid(), Guid.NewGuid(), branchId, Guid.NewGuid(),
                [Snapshot(sharedLineId), Snapshot(sharedLineId)]));

        Assert.Contains("FIN-020", ex.Message);
        Assert.False(await db.InvoiceGenerations.AnyAsync());
    }

    [Fact]
    public async Task FIN_020_CreateFromDispatch_NonPositiveSnapshotQty_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateFromDispatchAsync(
                Guid.NewGuid(), Guid.NewGuid(), branchId, Guid.NewGuid(),
                [Snapshot(qty: 0m)]));

        Assert.Contains("FIN-020", ex.Message);
        Assert.False(await db.InvoiceGenerations.AnyAsync());
    }

    #endregion

    #region FIN-020: Process creates invoice from snapshot (INC3)

    private static async Task<Guid> CreateWithSnapshotAsync(
        InvoiceGenerationService service,
        Guid branchId,
        Guid dispatchId,
        Guid salesOrderId,
        Guid customerId,
        IReadOnlyList<DispatchLineSnapshot> lines,
        DateTimeOffset dispatchedAt) =>
        await service.CreateFromDispatchAsync(dispatchId, salesOrderId, branchId, customerId, lines, dispatchedAt);

    [Fact]
    public async Task FIN_020_Process_CreatesIssuedInvoiceFromSnapshot()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var dispatchId = Guid.NewGuid();
        var salesOrderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var dispatchedAt = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId),
            documentSequences: new FakeDocumentSequences(),
            releaseCredit: new FakeReleaseCredit(),
            customerQuery: new FakeCustomerQuery());

        var generationId = await CreateWithSnapshotAsync(service, branchId, dispatchId, salesOrderId, customerId,
            [new DispatchLineSnapshot(Guid.NewGuid(), Guid.NewGuid(), 2m, 25m, 0m, 8m,
                SalesOrderQty: 5m, SalesOrderNetAmount: 125m, SalesOrderTaxAmount: 10m, SalesOrderTotalAmount: 135m)],
            dispatchedAt);

        await service.ProcessGenerationAsync(generationId);

        var generation = await db.InvoiceGenerations.FirstAsync(g => g.Id == generationId);
        Assert.Equal(InvoiceGenerationStatus.Succeeded, generation.Status);
        Assert.NotNull(generation.CustomerInvoiceId);

        var invoice = await db.CustomerInvoices.Include(i => i.Lines)
            .FirstAsync(i => i.Id == generation.CustomerInvoiceId);
        Assert.Equal(CustomerInvoiceStatus.Issued, invoice.Status);
        Assert.Equal("INV-00000001", invoice.InvoiceNumber);
        Assert.Equal(dispatchId, invoice.DispatchId);
        Assert.Equal(salesOrderId, invoice.SalesOrderId);
        Assert.Equal(dispatchedAt, invoice.InvoiceDate);
        Assert.Equal(dispatchedAt.AddDays(30), invoice.DueDate);
        Assert.Equal(0m, invoice.ShippingAmount);
        Assert.Equal(50m, invoice.Subtotal);
        Assert.Equal(4m, invoice.TaxAmount);
        Assert.Equal(54m, invoice.TotalAmount);

        var line = Assert.Single(invoice.Lines);
        Assert.Equal(2m, line.Qty);
        Assert.Equal(25m, line.UnitPrice);
        Assert.Equal(50m, line.NetAmount);
        Assert.Equal(4m, line.TaxAmount);
        Assert.Equal(54m, line.TotalAmount);

        var attempt = await db.InvoiceGenerationAttempts.SingleAsync();
        Assert.Equal("Succeeded", attempt.Status);
        Assert.Equal(1, attempt.AttemptNumber);
    }

    [Fact]
    public async Task FIN_021_Process_ProratesDiscountAndRecomputesTaxOnDispatchedNet()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId),
            documentSequences: new FakeDocumentSequences(),
            releaseCredit: new FakeReleaseCredit(),
            customerQuery: new FakeCustomerQuery());

        var generationId = await CreateWithSnapshotAsync(service, branchId,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            [new DispatchLineSnapshot(Guid.NewGuid(), Guid.NewGuid(), 4m, 100m, 10m, 10m,
                SalesOrderQty: 10m, SalesOrderNetAmount: 990m, SalesOrderTaxAmount: 99m, SalesOrderTotalAmount: 1089m)],
            new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));

        await service.ProcessGenerationAsync(generationId);

        var line = await db.CustomerInvoiceLines.SingleAsync();
        Assert.Equal(4m, line.Discount);
        Assert.Equal(396m, line.NetAmount);
        Assert.Equal(39.60m, line.TaxAmount);
        Assert.Equal(435.60m, line.TotalAmount);
    }

    [Fact]
    public async Task FIN_021_FinalPartialInvoice_AbsorbsRoundingRemainder_TotalsEqualSalesOrderTotal()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var salesOrderLineId = Guid.NewGuid();
        var salesOrderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId),
            documentSequences: new FakeDocumentSequences(),
            releaseCredit: new FakeReleaseCredit(),
            customerQuery: new FakeCustomerQuery());
        var dispatchedAt = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

        for (var i = 0; i < 3; i++)
        {
            var generationId = await CreateWithSnapshotAsync(service, branchId,
                Guid.NewGuid(), salesOrderId, customerId,
                [new DispatchLineSnapshot(salesOrderLineId, Guid.NewGuid(), 1m, 33.335m, 0m, 8.25m,
                    SalesOrderQty: 3m, SalesOrderNetAmount: 100.01m, SalesOrderTaxAmount: 8.25m, SalesOrderTotalAmount: 108.26m)],
                dispatchedAt);
            await service.ProcessGenerationAsync(generationId);
        }

        var lines = await db.CustomerInvoiceLines.OrderBy(l => l.NetAmount).ToListAsync();
        Assert.Equal(3, lines.Count);
        Assert.Equal(100.01m, lines.Sum(l => l.NetAmount));
        Assert.Equal(8.25m, lines.Sum(l => l.TaxAmount));
        Assert.Equal(108.26m, lines.Sum(l => l.TotalAmount));
        Assert.Contains(33.33m, lines.Select(l => l.NetAmount));
    }

    [Fact]
    public async Task FIN_050_Tax_PerLine_FromConfiguredRate_GoldenValues()
    {
        // FIN-050 (P1A): Tax per line from configured rates; totals per §6.6.2.
        // FIN-CALC-05: tax-exclusive line prices.
        // FIN-CALC-06: per line gross = unitPrice*qty; net = gross - discount;
        // tax on net; store net+tax separately; line total = net+tax.
        // FIN-CALC-09: round each component half away from zero to scale 2.
        // FIN-CALC-08: totals = sum of rounded line components (no second rounding).
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId),
            documentSequences: new FakeDocumentSequences(),
            releaseCredit: new FakeReleaseCredit(),
            customerQuery: new FakeCustomerQuery());

        // Line: qty=10, unitPrice=100 → gross=1000; discount=100 → net=900;
        // taxRate=10 → tax=Round(900*10/100)=90; total=990.
        var generationId = await CreateWithSnapshotAsync(service, branchId,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            [new DispatchLineSnapshot(Guid.NewGuid(), Guid.NewGuid(), 10m, 100m, 100m, 10m,
                SalesOrderQty: 10m, SalesOrderNetAmount: 900m, SalesOrderTaxAmount: 90m, SalesOrderTotalAmount: 990m)],
            new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));

        await service.ProcessGenerationAsync(generationId);

        var line = await db.CustomerInvoiceLines.SingleAsync();
        Assert.Equal(100m, line.Discount);
        Assert.Equal(900m, line.NetAmount);
        Assert.Equal(90m, line.TaxAmount);
        Assert.Equal(990m, line.TotalAmount);

        var invoice = await db.CustomerInvoices.SingleAsync();
        Assert.Equal(900m, invoice.Subtotal);
        Assert.Equal(90m, invoice.TaxAmount);
        Assert.Equal(990m, invoice.TotalAmount);
    }

    [Fact]
    public async Task FIN_021_DueDate_FromPaymentTerm()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId),
            documentSequences: new FakeDocumentSequences(),
            releaseCredit: new FakeReleaseCredit(),
            customerQuery: new FakeCustomerQuery { DueDaysValue = 14 });
        var dispatchedAt = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

        var generationId = await CreateWithSnapshotAsync(service, branchId,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            [new DispatchLineSnapshot(Guid.NewGuid(), Guid.NewGuid(), 1m, 10m, 0m, 0m,
                SalesOrderQty: 1m, SalesOrderNetAmount: 10m, SalesOrderTaxAmount: 0m, SalesOrderTotalAmount: 10m)],
            dispatchedAt);

        await service.ProcessGenerationAsync(generationId);

        var invoice = await db.CustomerInvoices.SingleAsync();
        Assert.Equal(dispatchedAt.AddDays(14), invoice.DueDate);
    }

    [Fact]
    public async Task FIN_021_DueDate_Fallback30Days_WhenNoPaymentTerm()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId),
            documentSequences: new FakeDocumentSequences(),
            releaseCredit: new FakeReleaseCredit(),
            customerQuery: new FakeCustomerQuery { DueDaysValue = null });
        var dispatchedAt = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

        var generationId = await CreateWithSnapshotAsync(service, branchId,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            [new DispatchLineSnapshot(Guid.NewGuid(), Guid.NewGuid(), 1m, 10m, 0m, 0m,
                SalesOrderQty: 1m, SalesOrderNetAmount: 10m, SalesOrderTaxAmount: 0m, SalesOrderTotalAmount: 10m)],
            dispatchedAt);

        await service.ProcessGenerationAsync(generationId);

        var invoice = await db.CustomerInvoices.SingleAsync();
        Assert.Equal(dispatchedAt.AddDays(30), invoice.DueDate);
    }

    [Fact]
    public async Task FIN_022_AutoInvoice_StartsIssued_OverdueDerived()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId),
            documentSequences: new FakeDocumentSequences(),
            releaseCredit: new FakeReleaseCredit(),
            customerQuery: new FakeCustomerQuery());
        var dispatchedAt = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

        var generationId = await CreateWithSnapshotAsync(service, branchId,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            [new DispatchLineSnapshot(Guid.NewGuid(), Guid.NewGuid(), 1m, 10m, 0m, 0m,
                SalesOrderQty: 1m, SalesOrderNetAmount: 10m, SalesOrderTaxAmount: 0m, SalesOrderTotalAmount: 10m)],
            dispatchedAt);

        await service.ProcessGenerationAsync(generationId);

        var invoice = await db.CustomerInvoices.SingleAsync();
        Assert.Equal(CustomerInvoiceStatus.Issued, invoice.Status);
        Assert.False(invoice.IsOverdue(dispatchedAt));
        Assert.True(invoice.IsOverdue(dispatchedAt.AddDays(31)));
    }

    [Fact]
    public void FIN_023_IssuedInvoice_HasNoMutationPath()
    {
        var serviceMethods = typeof(InvoiceGenerationService)
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Select(m => m.Name)
            .ToList();
        Assert.DoesNotContain(serviceMethods, n =>
            n.Contains("UpdateCustomerInvoice") || n.Contains("ModifyCustomerInvoice") || n.Contains("DeleteCustomerInvoice"));

        var invoiceMethods = typeof(CustomerInvoice)
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Select(m => m.Name)
            .ToList();
        Assert.DoesNotContain(invoiceMethods, n => n.StartsWith("Update") || n.StartsWith("SetTotals"));
    }

    [Fact]
    public async Task FIN_026_SecondDispatch_SecondInvoiceSameSalesOrder()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var salesOrderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId),
            documentSequences: new FakeDocumentSequences(),
            releaseCredit: new FakeReleaseCredit(),
            customerQuery: new FakeCustomerQuery());
        var dispatchedAt = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

        foreach (var _ in new[] { 0, 1 })
        {
            var generationId = await CreateWithSnapshotAsync(service, branchId,
                Guid.NewGuid(), salesOrderId, customerId,
                [new DispatchLineSnapshot(Guid.NewGuid(), Guid.NewGuid(), 1m, 10m, 0m, 0m,
                    SalesOrderQty: 1m, SalesOrderNetAmount: 10m, SalesOrderTaxAmount: 0m, SalesOrderTotalAmount: 10m)],
                dispatchedAt);
            await service.ProcessGenerationAsync(generationId);
        }

        var invoices = await db.CustomerInvoices.ToListAsync();
        Assert.Equal(2, invoices.Count);
        Assert.All(invoices, i => Assert.Equal(salesOrderId, i.SalesOrderId));
        Assert.Equal(2, invoices.Select(i => i.DispatchId).Distinct().Count());
    }

    [Fact]
    public async Task FIN_020a_ProcessRetry_NeverDuplicatesInvoice()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId),
            documentSequences: new FakeDocumentSequences(),
            releaseCredit: new FakeReleaseCredit(),
            customerQuery: new FakeCustomerQuery());

        var generationId = await CreateWithSnapshotAsync(service, branchId,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            [new DispatchLineSnapshot(Guid.NewGuid(), Guid.NewGuid(), 1m, 10m, 0m, 0m,
                SalesOrderQty: 1m, SalesOrderNetAmount: 10m, SalesOrderTaxAmount: 0m, SalesOrderTotalAmount: 10m)],
            new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));

        await service.ProcessGenerationAsync(generationId);
        await service.ProcessGenerationAsync(generationId);

        Assert.Equal(1, await db.CustomerInvoices.CountAsync());
        var generation = await db.InvoiceGenerations.FirstAsync(g => g.Id == generationId);
        Assert.Equal(InvoiceGenerationStatus.Succeeded, generation.Status);
        Assert.Equal(1, await db.InvoiceGenerationAttempts.CountAsync());
    }

    [Fact]
    public async Task FIN_029_FailedGeneration_NoInvoiceRow_StockUntouched()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var sequences = new FakeDocumentSequences { ThrowOnNext = true };
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId),
            documentSequences: sequences,
            releaseCredit: new FakeReleaseCredit(),
            customerQuery: new FakeCustomerQuery());

        var generationId = await CreateWithSnapshotAsync(service, branchId,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            [new DispatchLineSnapshot(Guid.NewGuid(), Guid.NewGuid(), 1m, 10m, 0m, 0m,
                SalesOrderQty: 1m, SalesOrderNetAmount: 10m, SalesOrderTaxAmount: 0m, SalesOrderTotalAmount: 10m)],
            new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ProcessGenerationAsync(generationId));
        Assert.Contains("Sequence allocation failed", ex.Message);

        var generation = await db.InvoiceGenerations.FirstAsync(g => g.Id == generationId);
        Assert.Equal(InvoiceGenerationStatus.Failed, generation.Status);
        Assert.Null(generation.CustomerInvoiceId);
        Assert.Equal(0, await db.CustomerInvoices.CountAsync());
        Assert.Equal(1, await db.InvoiceGenerationLines.CountAsync());

        var attempt = await db.InvoiceGenerationAttempts.SingleAsync();
        Assert.Equal("Failed", attempt.Status);
    }

    [Fact]
    public async Task FIN_038_RetryAfterFailed_ReprocessesAndSucceeds()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var dispatchId = Guid.NewGuid();
        var sequences = new FakeDocumentSequences { ThrowOnNext = true };
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId),
            documentSequences: sequences,
            releaseCredit: new FakeReleaseCredit(),
            customerQuery: new FakeCustomerQuery());

        var generationId = await CreateWithSnapshotAsync(service, branchId,
            dispatchId, Guid.NewGuid(), Guid.NewGuid(),
            [new DispatchLineSnapshot(Guid.NewGuid(), Guid.NewGuid(), 1m, 10m, 0m, 0m,
                SalesOrderQty: 1m, SalesOrderNetAmount: 10m, SalesOrderTaxAmount: 0m, SalesOrderTotalAmount: 10m)],
            new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ProcessGenerationAsync(generationId));

        sequences.ThrowOnNext = false;
        await service.RetryGenerationAsync(dispatchId);

        var generation = await db.InvoiceGenerations.FirstAsync(g => g.Id == generationId);
        Assert.Equal(InvoiceGenerationStatus.Succeeded, generation.Status);
        Assert.Equal(1, await db.CustomerInvoices.CountAsync());
        var attempts = await db.InvoiceGenerationAttempts.OrderBy(a => a.AttemptNumber).ToListAsync();
        Assert.Equal(2, attempts.Count);
        Assert.Equal("Failed", attempts[0].Status);
        Assert.Equal("Succeeded", attempts[1].Status);
    }

    [Fact]
    public async Task FIN_027_Process_SucceededLinksCustomerInvoiceId()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var dispatchId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId),
            documentSequences: new FakeDocumentSequences(),
            releaseCredit: new FakeReleaseCredit(),
            customerQuery: new FakeCustomerQuery());

        var generationId = await CreateWithSnapshotAsync(service, branchId,
            dispatchId, Guid.NewGuid(), Guid.NewGuid(),
            [new DispatchLineSnapshot(Guid.NewGuid(), Guid.NewGuid(), 1m, 10m, 0m, 0m,
                SalesOrderQty: 1m, SalesOrderNetAmount: 10m, SalesOrderTaxAmount: 0m, SalesOrderTotalAmount: 10m)],
            new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));

        await service.ProcessGenerationAsync(generationId);

        var generation = await db.InvoiceGenerations.FirstAsync(g => g.Id == generationId);
        Assert.NotNull(generation.CustomerInvoiceId);
        var invoice = await db.CustomerInvoices.FirstAsync(i => i.Id == generation.CustomerInvoiceId);
        Assert.Equal(dispatchId, invoice.DispatchId);
    }

    #endregion

    #region Fakes

    private sealed class FakeCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserId => userId;
        public bool IsAuthenticated => true;
    }

    private sealed class FakeCorrelationIdProvider : ICorrelationIdProvider
    {
        public string? GetCorrelationId() => null;
    }

    private sealed class FakeBranchGuard(Guid accessibleBranchId) : IBranchGuard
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

    private sealed class FakePermissionResolver : IPermissionResolver
    {
        public bool GrantAll { get; set; } = true;
        public Task<bool> HasPermissionAsync(
            Guid userId, string permissionCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(GrantAll);
    }

    private sealed class FakeIdempotencyStore : IIdempotencyStore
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

        public Task CompleteAsync(string key, string? responseSnapshotJson, CancellationToken cancellationToken = default)
        {
            _rows[key] = (_rows[key].Hash, "Completed");
            return Task.CompletedTask;
        }

        public Task ReleaseAsync(string key, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class FakeOutbox : IOutbox
    {
        public Task EnqueueAsync(
            string eventType, string payloadJson, int version,
            string? correlationId, Guid? causationId = null,
            string? branchId = null,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class FakeSessionFactory : IDbSessionFactory
    {
        public Task<IDbSession> BeginAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IDbSession>(new FakeSession());

        private sealed class FakeSession : IDbSession
        {
            public bool IsCompleted => false;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            public Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task RollbackAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        }
    }

    private sealed class FakeAuditWriter : IAuditWriter
    {
        public List<string> Actions { get; } = new();

        public Task WriteAsync(
            string actorType, string? actorId, string action, string? entityType,
            string? entityId, string? branchId, string? detailsJson,
            CancellationToken cancellationToken = default)
        {
            Actions.Add(action);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeDocumentSequences : IDocumentSequenceService
    {
        private int _counter;

        public bool ThrowOnNext { get; set; }

        public Task<string> NextAsync(
            string scope, string prefix, int padWidth, CancellationToken cancellationToken = default)
        {
            if (ThrowOnNext)
            {
                throw new InvalidOperationException("Sequence allocation failed (test).");
            }

            _counter++;
            return Task.FromResult($"{prefix}-{_counter.ToString().PadLeft(padWidth, '0')}");
        }
    }

    private sealed class FakeReleaseCredit : IReleaseCredit
    {
        public List<decimal> ReleasedAmounts { get; } = new();

        public Task<ReleaseResultDto> ReleaseAsync(
            Guid customerId, Guid salesOrderId, decimal amount,
            Guid correlationId, string idempotencyKey, CancellationToken cancellationToken = default)
        {
            ReleasedAmounts.Add(amount);
            return Task.FromResult(new ReleaseResultDto(true, amount, 0m, "1"));
        }
    }

    private sealed class FakeCustomerQuery : ICustomerQuery
    {
        public int? DueDaysValue { get; set; }

        public Task<CustomerCreditDto?> GetCustomerCreditAsync(
            Guid customerId, CancellationToken cancellationToken = default) =>
            Task.FromResult<CustomerCreditDto?>(new CustomerCreditDto(customerId, 100000m, "Active"));

        public Task<CustomerDto?> GetCustomerAsync(
            Guid customerId, CancellationToken cancellationToken = default) =>
            Task.FromResult<CustomerDto?>(new CustomerDto(customerId, "CUST-1", "Customer", "Active")
            {
                DueDays = DueDaysValue,
            });
    }

    private sealed class FakeNotificationStore : INotificationStore
    {
        public Task<Guid> RaiseAsync(
            string notificationType, string? userId, string? branchId,
            string title, string body, string? link,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Guid.NewGuid());

        public Task MarkReadAsync(Guid notificationId, string userId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<PagedResult<NotificationItem>> ListVisibleToUserAsync(
            Guid userId, int page, int pageSize, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PagedResult<NotificationItem>(Array.Empty<NotificationItem>(), 0, page, pageSize));

        public Task<bool> TryClaimDeliveryAttemptAsync(
            Guid notificationId, int expectedAttempts, DateTimeOffset leaseUntil,
            CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task RecordDeliveryAttemptAsync(
            Guid notificationId, bool succeeded, int attempts, string? error,
            DateTimeOffset? nextAttemptAt, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<NotificationDeliveryItem>> ListDueForDeliveryAsync(
            int limit, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<NotificationDeliveryItem>>(Array.Empty<NotificationDeliveryItem>());

        public Task<NotificationMarkSentResult> MarkSentManuallyAsync(
            Guid notificationId, CancellationToken cancellationToken = default) =>
            Task.FromResult(NotificationMarkSentResult.NotFound);
    }

    #endregion

    #region FIN-036: final-partial rounding remainder exclusion

    /// <summary>
    /// FIN-036: two partial dispatches on one sales-order line with a rounding
    /// remainder. The final partial absorbs the residual so that the sum of
    /// invoice net amounts equals the sales-order net. The current generation
    /// is excluded from the "already invoiced" sum when deciding whether it is
    /// final (gen.Id != generation.Id).
    ///
    /// NOTE: this test passes on both the old and the new
    /// IsFinalDispatchForLineAsync. For sequential execution they are
    /// algebraically equivalent (old: dispatchedTotal >= qty includes the
    /// current generation; new: priorDispatched + currentQty >= qty excludes
    /// it then adds it back), so this regression test guards the
    /// rounding-remainder behaviour only — it does NOT prove the FIN-036
    /// race and does not distinguish old vs new logic.
    /// Requirement IDs are included in every test name (NFR-051).
    /// </summary>
    [Fact]
    public async Task FIN_036_TwoPartialDispatches_RoundingRemainder_AbsorbedByFinal_Regression()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var salesOrderLineId = Guid.NewGuid();
        var salesOrderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var service = BuildService(db, new FakeNotificationStore(), new FakeBranchGuard(branchId),
            documentSequences: new FakeDocumentSequences(),
            releaseCredit: new FakeReleaseCredit(),
            customerQuery: new FakeCustomerQuery());
        var dispatchedAt = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

        // Dispatch 1: 1 of 2 units — not final, no remainder absorption.
        var gen1Id = await CreateWithSnapshotAsync(service, branchId,
            Guid.NewGuid(), salesOrderId, customerId,
            [new DispatchLineSnapshot(salesOrderLineId, Guid.NewGuid(), 1m, 33.335m, 0m, 8.25m,
                SalesOrderQty: 2m, SalesOrderNetAmount: 66.67m, SalesOrderTaxAmount: 5.50m, SalesOrderTotalAmount: 72.17m)],
            dispatchedAt);
        await service.ProcessGenerationAsync(gen1Id);

        // Dispatch 2: final 1 of 2 units — absorbs the rounding remainder.
        var gen2Id = await CreateWithSnapshotAsync(service, branchId,
            Guid.NewGuid(), salesOrderId, customerId,
            [new DispatchLineSnapshot(salesOrderLineId, Guid.NewGuid(), 1m, 33.335m, 0m, 8.25m,
                SalesOrderQty: 2m, SalesOrderNetAmount: 66.67m, SalesOrderTaxAmount: 5.50m, SalesOrderTotalAmount: 72.17m)],
            dispatchedAt);
        await service.ProcessGenerationAsync(gen2Id);

        var lines = await db.CustomerInvoiceLines.OrderBy(l => l.NetAmount).ToListAsync();
        Assert.Equal(2, lines.Count);
        Assert.Equal(66.67m, lines.Sum(l => l.NetAmount));   // Σ invoice nets = SO net
    }

    #endregion

}
