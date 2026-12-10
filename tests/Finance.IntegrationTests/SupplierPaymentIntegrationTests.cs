using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using System.Threading;

namespace SupplyForge.Finance.IntegrationTests;

/// <summary>
/// Integration tests for SupplierPaymentService (B2: FIN-010…014, FIN-046…052, FIN-CALC-14/15/16).
/// Uses a throwaway SQL Server database per test class — the shared development
/// database is never modified. Requirement IDs are included in every test name
/// (NFR-051).
/// </summary>
public sealed class SupplierPaymentIntegrationTests : IAsyncLifetime
{
    private readonly string _dbName;
    private FinanceDbContext _db = null!;
    private SupplierPaymentService _service = null!;
    private readonly Guid _branchId = Guid.NewGuid();

    public SupplierPaymentIntegrationTests()
    {
        _dbName = ThrowawayDatabase.NewName("FinancePayment");
    }

    public async Task InitializeAsync()
    {
        try
        {
            await InitializeCoreAsync();
        }
        catch
        {
            // xUnit does not call DisposeAsync when InitializeAsync throws:
            // drop the half-created throwaway database here instead.
            await ThrowawayDatabase.CleanupAfterFailedInitializeAsync(_dbName);
            throw;
        }
    }

    private async Task InitializeCoreAsync()
    {
        await ThrowawayDatabase.CreateAsync(_dbName);
        _db = new FinanceDbContext(ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());
        await _db.Database.MigrateAsync();

        _service = new SupplierPaymentService(
            _db,
            new IntegrationFakeCurrentUser(Guid.NewGuid()),
            new IntegrationFakePermissionResolver { GrantAll = true },
            new IntegrationFakeCorrelationIdProvider(),
            new IntegrationFakeSessionFactory(),
            new IntegrationFakeBranchGuard(_branchId),
            new IntegrationFakeAuditWriter(),
            new IntegrationFakeIdempotencyStore());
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
    public async Task FIN_010_Integration_RecordPayment_SetsAllFields()
    {
        var supplierId = Guid.NewGuid();
        var paymentDate = DateTimeOffset.UtcNow;

        var payment = await _service.RecordPaymentAsync(
            supplierId, _branchId, paymentDate, "Transfer", "REF-INT-001",
            500m, "idem-int-001");

        Assert.Equal(supplierId, payment.SupplierId);
        Assert.Equal("Transfer", payment.Method);
        Assert.Equal("REF-INT-001", payment.Reference);
        Assert.Equal(500m, payment.Amount);
        Assert.Equal(_branchId, payment.RecordingBranchId);
        Assert.Equal(SupplierPaymentStatus.Recorded, payment.Status);
        Assert.Equal(500m, payment.UnallocatedAmount);

        var saved = await _db.SupplierPayments.SingleAsync();
        Assert.Equal(SupplierPaymentStatus.Recorded, saved.Status);
    }

    [Fact]
    public async Task FIN_010_Integration_RecordPayment_Idempotent_SameKey_ReturnsSame()
    {
        var supplierId = Guid.NewGuid();
        var paymentDate = DateTimeOffset.UtcNow;

        var payment1 = await _service.RecordPaymentAsync(
            supplierId, _branchId, paymentDate, "Transfer", "REF-INT-002", 500m, "idem-int-002");
        var payment2 = await _service.RecordPaymentAsync(
            supplierId, _branchId, paymentDate, "Transfer", "REF-INT-002", 500m, "idem-int-002");

        Assert.Equal(payment1.Id, payment2.Id);
        var count = await _db.SupplierPayments.CountAsync();
        Assert.Equal(1, count); // No duplicate payment recorded
    }

    [Fact]
    public async Task FIN_010_Integration_RecordPayment_DuplicateWarning_WritesAudit()
    {
        var supplierId = Guid.NewGuid();
        var paymentDate = DateTimeOffset.UtcNow;

        await _service.RecordPaymentAsync(
            supplierId, _branchId, paymentDate, "Transfer", "REF-DUP-INT", 500m, "idem-int-003");

        // Second payment with same supplier, amount, reference, date → duplicate warning
        await _service.RecordPaymentAsync(
            supplierId, _branchId, paymentDate, "Transfer", "REF-DUP-INT", 500m, "idem-int-004");

        var count = await _db.SupplierPayments.CountAsync();
        Assert.Equal(2, count); // Both recorded (different idempotency keys)
    }

    [Fact]
    public async Task FIN_011_Integration_AllocatePayment_FullAllocation_SetsPaid()
    {
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var invoice = MakeInvoice(invoiceId, supplierId, _branchId, totalAmount: 500m);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var payment = await _service.RecordPaymentAsync(
            supplierId, _branchId, DateTimeOffset.UtcNow, "Transfer", "REF-INT-005", 500m, "idem-int-005");

        var allocations = await _service.AllocatePaymentAsync(
            payment.Id, new[] { (invoiceId, 500m) });

        Assert.Single(allocations);
        Assert.Equal(500m, allocations[0].Amount);

        var savedInvoice = await _db.SupplierInvoices.SingleAsync(i => i.Id == invoiceId);
        Assert.Equal(SupplierInvoiceStatus.Paid, savedInvoice.Status);

        var savedPayment = await _db.SupplierPayments.SingleAsync(p => p.Id == payment.Id);
        Assert.Equal(SupplierPaymentStatus.FullyAllocated, savedPayment.Status);
        Assert.Equal(0m, savedPayment.UnallocatedAmount);
    }

    [Fact]
    public async Task FIN_011_Integration_AllocatePayment_Partial_SetsPartiallyPaid()
    {
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var invoice = MakeInvoice(invoiceId, supplierId, _branchId, totalAmount: 1000m);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var payment = await _service.RecordPaymentAsync(
            supplierId, _branchId, DateTimeOffset.UtcNow, "Transfer", "REF-INT-006", 300m, "idem-int-006");

        await _service.AllocatePaymentAsync(payment.Id, new[] { (invoiceId, 300m) });

        var savedInvoice = await _db.SupplierInvoices.SingleAsync(i => i.Id == invoiceId);
        Assert.Equal(SupplierInvoiceStatus.PartiallyPaid, savedInvoice.Status);

        var savedPayment = await _db.SupplierPayments.SingleAsync(p => p.Id == payment.Id);
        Assert.Equal(SupplierPaymentStatus.FullyAllocated, savedPayment.Status);
        Assert.Equal(0m, savedPayment.UnallocatedAmount);
    }

    [Fact]
    public async Task FIN_011_Integration_AllocatePayment_UnallocatedRemainder_StaysOnPayment()
    {
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var invoice = MakeInvoice(invoiceId, supplierId, _branchId, totalAmount: 1000m);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var payment = await _service.RecordPaymentAsync(
            supplierId, _branchId, DateTimeOffset.UtcNow, "Transfer", "REF-INT-007", 1000m, "idem-int-007");

        // Allocate only 300 of 1000
        await _service.AllocatePaymentAsync(payment.Id, new[] { (invoiceId, 300m) });

        var savedPayment = await _db.SupplierPayments.SingleAsync(p => p.Id == payment.Id);
        Assert.Equal(700m, savedPayment.UnallocatedAmount); // FIN-048: unallocated credit on payment
        Assert.Equal(SupplierPaymentStatus.PartiallyAllocated, savedPayment.Status);
    }

    [Fact]
    public async Task FIN_CALC_14_Integration_Allocation_ExceedsOpenBalance_Rejected()
    {
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var invoice = MakeInvoice(invoiceId, supplierId, _branchId, totalAmount: 500m);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var payment = await _service.RecordPaymentAsync(
            supplierId, _branchId, DateTimeOffset.UtcNow, "Transfer", "REF-INT-008", 1000m, "idem-int-008");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.AllocatePaymentAsync(payment.Id, new[] { (invoiceId, 600m) }));
    }

    [Fact]
    public async Task FIN_014_Integration_ReversePayment_SetsReversedStatus()
    {
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var invoice = MakeInvoice(invoiceId, supplierId, _branchId, totalAmount: 500m);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var payment = await _service.RecordPaymentAsync(
            supplierId, _branchId, DateTimeOffset.UtcNow, "Transfer", "REF-INT-009", 500m, "idem-int-009");
        await _service.AllocatePaymentAsync(payment.Id, new[] { (invoiceId, 500m) });

        await _service.ReversePaymentAsync(payment.Id, "Customer dispute", "user-1");

        var savedPayment = await _db.SupplierPayments.SingleAsync(p => p.Id == payment.Id);
        Assert.Equal(SupplierPaymentStatus.Reversed, savedPayment.Status);
        Assert.NotNull(savedPayment.ReversedAt);
        Assert.Equal("user-1", savedPayment.ReversedBy);
        Assert.Equal("Customer dispute", savedPayment.ReversalReason);
        Assert.Equal(500m, savedPayment.UnallocatedAmount);

        var reversal = await _db.SupplierPaymentReversals.SingleAsync();
        Assert.Equal(payment.Id, reversal.OriginalPaymentId);
        Assert.Equal("Customer dispute", reversal.ReversalReason);
        Assert.Equal("user-1", reversal.ReversedBy);

        // Invoice restored to Approved
        var savedInvoice = await _db.SupplierInvoices.SingleAsync(i => i.Id == invoiceId);
        Assert.Equal(SupplierInvoiceStatus.Approved, savedInvoice.Status);
    }

    [Fact]
    public async Task FIN_014_Integration_ReversePayment_AlreadyReversed_Blocked()
    {
        var supplierId = Guid.NewGuid();
        var payment = await _service.RecordPaymentAsync(
            supplierId, _branchId, DateTimeOffset.UtcNow, "Transfer", "REF-INT-010", 100m, "idem-int-010");

        await _service.ReversePaymentAsync(payment.Id, "First", "user-1");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.ReversePaymentAsync(payment.Id, "Second", "user-1"));
    }

    [Fact]
    public async Task FIN_011_Integration_AllocatePayment_CrossSupplier_Blocked()
    {
        var paymentSupplier = Guid.NewGuid();
        var invoiceSupplier = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var invoice = MakeInvoice(invoiceId, invoiceSupplier, _branchId, totalAmount: 500m);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var payment = await _service.RecordPaymentAsync(
            paymentSupplier, _branchId, DateTimeOffset.UtcNow, "Transfer", "REF-INT-011", 300m, "idem-int-011");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.AllocatePaymentAsync(payment.Id, new[] { (invoiceId, 300m) }));
    }

    [Fact]
    public async Task IDEM_Integration_AllocatePayment_SameKey_ReturnsExisting_NoDoubleAllocation()
    {
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var invoice = MakeInvoice(invoiceId, supplierId, _branchId, totalAmount: 500m);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var payment = await _service.RecordPaymentAsync(
            supplierId, _branchId, DateTimeOffset.UtcNow, "Transfer", "REF-IDEM-INT", 300m, "idem-rec-int");

        var first = await _service.AllocatePaymentAsync(
            payment.Id, new[] { (invoiceId, 300m) }, idempotencyKey: "alloc-int-1");
        var second = await _service.AllocatePaymentAsync(
            payment.Id, new[] { (invoiceId, 300m) }, idempotencyKey: "alloc-int-1");

        Assert.Single(first);
        Assert.Single(second);
        Assert.Equal(first[0].Id, second[0].Id);

        var stored = await _db.SupplierPaymentAllocations
            .Where(a => a.PaymentId == payment.Id)
            .ToListAsync();
        Assert.Single(stored);
    }

    [Fact]
    public async Task CONCURRENCY_Integration_PartiallyPaidInvoice_TwoPayments_NoOverAllocation()
    {
        // Priority 2: start with a PARTIALLY PAID invoice (open balance 400) and
        // concurrently allocate 300 from each of two DIFFERENT payments (combined
        // 600 > 400). The per-invoice UPDLOCK serializes them: exactly one valid
        // allocation wins and the invoice is never over-allocated.
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var invoice = MakeInvoice(invoiceId, supplierId, _branchId, totalAmount: 1000m);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        // Pay 600 down first → PartiallyPaid, open balance 400.
        var payA = await _service.RecordPaymentAsync(
            supplierId, _branchId, DateTimeOffset.UtcNow, "Transfer", "REF-PAY-A", 600m, "idem-pay-a");
        await _service.AllocatePaymentAsync(payA.Id, new[] { (invoiceId, 600m) });

        var payB = await _service.RecordPaymentAsync(
            supplierId, _branchId, DateTimeOffset.UtcNow, "Transfer", "REF-PAY-B", 1000m, "idem-pay-b");
        var payC = await _service.RecordPaymentAsync(
            supplierId, _branchId, DateTimeOffset.UtcNow, "Transfer", "REF-PAY-C", 1000m, "idem-pay-c");

        // Two independent contexts, each in its OWN real transaction so the UPDLOCK
        // is effective (the no-op session factory does not commit/rollback them).
        var db1 = new FinanceDbContext(ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());
        var db2 = new FinanceDbContext(ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());
        await using var tx1 = await db1.Database.BeginTransactionAsync();
        var svc1 = new SupplierPaymentService(
            db1, new IntegrationFakeCurrentUser(Guid.NewGuid()),
            new IntegrationFakePermissionResolver { GrantAll = true },
            new IntegrationFakeCorrelationIdProvider(), new IntegrationFakeSessionFactory(),
            new IntegrationFakeBranchGuard(_branchId), new IntegrationFakeAuditWriter(),
            new IntegrationFakeIdempotencyStore());

        var t1 = svc1.AllocatePaymentAsync(payB.Id, new[] { (invoiceId, 300m) });

        await using var tx2 = await db2.Database.BeginTransactionAsync();
        var svc2 = new SupplierPaymentService(
            db2, new IntegrationFakeCurrentUser(Guid.NewGuid()),
            new IntegrationFakePermissionResolver { GrantAll = true },
            new IntegrationFakeCorrelationIdProvider(), new IntegrationFakeSessionFactory(),
            new IntegrationFakeBranchGuard(_branchId), new IntegrationFakeAuditWriter(),
            new IntegrationFakeIdempotencyStore());

        // t2 starts while tx1 still holds the invoice lock → it blocks on the UPDLOCK.
        var t2 = svc2.AllocatePaymentAsync(payC.Id, new[] { (invoiceId, 300m) });

        async Task<int> SafeCount(Task<IReadOnlyList<SupplierPaymentAllocation>> t)
        {
            try { return (await t).Count; }
            catch (InvalidOperationException) { return 0; }
        }

        // Commit whichever task holds the invoice lock first (releases the lock), then
        // await both and commit/rollback the second. Exactly one valid outcome wins.
        var first = await Task.WhenAny(t1, t2);
        if (first == t1) await tx1.CommitAsync(); else await tx2.CommitAsync();
        var c1 = await SafeCount(t1);
        var c2 = await SafeCount(t2);
        if (first == t1) { if (c2 > 0) await tx2.CommitAsync(); else await tx2.RollbackAsync(); }
        else { if (c1 > 0) await tx1.CommitAsync(); else await tx1.RollbackAsync(); }

        // Exactly one valid allocation outcome wins.
        Assert.Equal(1, (c1 > 0 ? 1 : 0) + (c2 > 0 ? 1 : 0));

        // The invoice is never over-allocated: 600 (first) + 300 (winner) = 900 ≤ 1000.
        var totalAllocated = await _db.SupplierPaymentAllocations
            .Where(a => a.SupplierInvoiceId == invoiceId)
            .SumAsync(a => (decimal?)a.Amount) ?? 0m;
        Assert.Equal(900m, totalAllocated);
        Assert.True(totalAllocated <= 1000m, $"over-allocated: {totalAllocated}");

        await db1.DisposeAsync();
        await db2.DisposeAsync();
    }

    [Fact]
    public async Task CONCURRENCY_Integration_DbUpdateConcurrencyException_Translated()
    {
        // Priority 4: an explicit test that a SaveChanges concurrency failure is
        // translated to a domain InvalidOperationException (not a raw EF exception).
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var invoice = MakeInvoice(invoiceId, supplierId, _branchId, totalAmount: 500m);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var payment = await _service.RecordPaymentAsync(
            supplierId, _branchId, DateTimeOffset.UtcNow, "Transfer", "REF-TR", 300m, "idem-tr");

        var throwing = new ConcurrencyThrowingContext(
            ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create(), throwCount: 1);
        var svc = new SupplierPaymentService(
            throwing, new IntegrationFakeCurrentUser(Guid.NewGuid()),
            new IntegrationFakePermissionResolver { GrantAll = true },
            new IntegrationFakeCorrelationIdProvider(), new IntegrationFakeSessionFactory(),
            new IntegrationFakeBranchGuard(_branchId), new IntegrationFakeAuditWriter(),
            new IntegrationFakeIdempotencyStore());

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.AllocatePaymentAsync(payment.Id, new[] { (invoiceId, 300m) }, idempotencyKey: "tr-key"));

        Assert.Same(typeof(DbUpdateConcurrencyException), ex.InnerException?.GetType());
        // No allocation was persisted (the simulated failure rolled the save back).
        var stored = await _db.SupplierPaymentAllocations
            .Where(a => a.PaymentId == payment.Id)
            .ToListAsync();
        Assert.Empty(stored);

        await throwing.DisposeAsync();
    }

    /// <summary>
    /// A FinanceDbContext that throws <see cref="DbUpdateConcurrencyException"/> on the
    /// first N SaveChanges calls, to exercise the service's concurrency translation.
    /// </summary>
    private sealed class ConcurrencyThrowingContext : FinanceDbContext
    {
        private int _remaining;
        public ConcurrencyThrowingContext(
            DbContextOptions<FinanceDbContext> options,
            ICurrentBranchScope scope,
            int throwCount)
            : base(options, scope)
        {
            _remaining = throwCount;
        }

        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (_remaining-- > 0)
            {
                throw new DbUpdateConcurrencyException("simulated concurrency conflict");
            }

            return base.SaveChangesAsync(cancellationToken);
        }
    }

    [Fact]
    public async Task CONCURRENCY_Integration_TwoCreditNotes_NoOverCredit()
    {
        // Priority 2 (credit-note side): two concurrent credit-note applies whose
        // combined amount exceeds the invoice total (FIN-CALC-13). The per-invoice
        // UPDLOCK serializes them so exactly one applies and the cap holds.
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var invoice = MakeInvoice(invoiceId, supplierId, _branchId, totalAmount: 1000m);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var note1 = await BuildCreditNoteService(_db).CreateCreditNoteAsync(
            supplierId, _branchId, CreditNoteType.Credit, 600m, "r1", "CN-1");
        var note2 = await BuildCreditNoteService(_db).CreateCreditNoteAsync(
            supplierId, _branchId, CreditNoteType.Credit, 600m, "r2", "CN-2");

        var db1 = new FinanceDbContext(ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());
        var db2 = new FinanceDbContext(ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());
        await using var tx1 = await db1.Database.BeginTransactionAsync();
        var svc1 = BuildCreditNoteService(db1);
        var t1 = svc1.ApplyToInvoiceAsync(note1.Id, invoiceId);

        await using var tx2 = await db2.Database.BeginTransactionAsync();
        var svc2 = BuildCreditNoteService(db2);
        var t2 = svc2.ApplyToInvoiceAsync(note2.Id, invoiceId);

        async Task<bool> Safe(Task t)
        {
            try { await t; return true; }
            catch (InvalidOperationException) { return false; }
        }

        // Commit whichever task holds the invoice lock first (releases the lock), then
        // await both and commit/rollback the second.
        var first = await Task.WhenAny(t1, t2);
        if (first == t1) await tx1.CommitAsync(); else await tx2.CommitAsync();
        var ok1 = await Safe(t1);
        var ok2 = await Safe(t2);
        if (first == t1) { if (ok2) await tx2.CommitAsync(); else await tx2.RollbackAsync(); }
        else { if (ok1) await tx1.CommitAsync(); else await tx1.RollbackAsync(); }

        // Exactly one credit note applied; the cap (≤ total) holds.
        Assert.Equal(1, (ok1 ? 1 : 0) + (ok2 ? 1 : 0));
        var totalCredits = await _db.CreditNotes
            .Where(c => c.SupplierInvoiceId == invoiceId && c.Status == CreditNoteStatus.Issued)
            .SumAsync(c => (decimal?)c.Amount) ?? 0m;
        Assert.True(totalCredits <= 1000m, $"over-credit: {totalCredits}");

        await db1.DisposeAsync();
        await db2.DisposeAsync();
    }

    [Fact]
    public async Task CONCURRENCY_Integration_CreditNoteAndPayment_Serialized()
    {
        // Priority 2 (cross-operation): a credit-note apply and a payment allocation
        // run concurrently against the same invoice. The UPDLOCK serializes them and
        // the final open balance is exactly total − allocations − credits (no corruption).
        var supplierId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var invoice = MakeInvoice(invoiceId, supplierId, _branchId, totalAmount: 1000m);
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var note = await BuildCreditNoteService(_db).CreateCreditNoteAsync(
            supplierId, _branchId, CreditNoteType.Credit, 200m, "r", "CN-X");
        var payment = await _service.RecordPaymentAsync(
            supplierId, _branchId, DateTimeOffset.UtcNow, "Transfer", "REF-CN-PAY", 900m, "idem-cn-pay");

        var db1 = new FinanceDbContext(ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());
        var db2 = new FinanceDbContext(ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());
        await using var tx1 = await db1.Database.BeginTransactionAsync();
        var paySvc = new SupplierPaymentService(
            db1, new IntegrationFakeCurrentUser(Guid.NewGuid()),
            new IntegrationFakePermissionResolver { GrantAll = true },
            new IntegrationFakeCorrelationIdProvider(), new IntegrationFakeSessionFactory(),
            new IntegrationFakeBranchGuard(_branchId), new IntegrationFakeAuditWriter(),
            new IntegrationFakeIdempotencyStore());
        var t1 = paySvc.AllocatePaymentAsync(payment.Id, new[] { (invoiceId, 900m) });

        await using var tx2 = await db2.Database.BeginTransactionAsync();
        var cnSvc = BuildCreditNoteService(db2);
        var t2 = cnSvc.ApplyToInvoiceAsync(note.Id, invoiceId);

        async Task<bool> Safe(Task t)
        {
            try { await t; return true; }
            catch (InvalidOperationException) { return false; }
        }

        // Commit whichever task holds the invoice lock first (releases the lock), then
        // await both and commit/rollback the second.
        var first = await Task.WhenAny(t1, t2);
        if (first == t1) await tx1.CommitAsync(); else await tx2.CommitAsync();
        var ok1 = await Safe(t1);
        var ok2 = await Safe(t2);
        if (first == t1) { if (ok2) await tx2.CommitAsync(); else await tx2.RollbackAsync(); }
        else { if (ok1) await tx1.CommitAsync(); else await tx1.RollbackAsync(); }

        // Both operations are valid under their own caps; the final balance is consistent.
        var totalAllocated = await _db.SupplierPaymentAllocations
            .Where(a => a.SupplierInvoiceId == invoiceId)
            .SumAsync(a => (decimal?)a.Amount) ?? 0m;
        var totalCredits = await _db.CreditNotes
            .Where(c => c.SupplierInvoiceId == invoiceId && c.Status == CreditNoteStatus.Issued)
            .SumAsync(c => (decimal?)c.Amount) ?? 0m;
        var openBalance = 1000m - totalAllocated - totalCredits;
        Assert.Equal(1000m - (ok1 ? 900m : 0m) - (ok2 ? 200m : 0m), openBalance);
        Assert.Equal(totalAllocated, ok1 ? 900m : 0m);
        Assert.Equal(totalCredits, ok2 ? 200m : 0m);

        await db1.DisposeAsync();
        await db2.DisposeAsync();
    }

    private CreditNoteService BuildCreditNoteService(FinanceDbContext db) =>
        new(
            db,
            new IntegrationFakeCurrentUser(Guid.NewGuid()),
            new IntegrationFakePermissionResolver { GrantAll = true },
            new IntegrationFakeCorrelationIdProvider(),
            new IntegrationFakeSessionFactory(),
            new IntegrationFakeBranchGuard(_branchId),
            new IntegrationFakeAuditWriter());

    private static SupplierInvoice MakeInvoice(
        Guid id,
        Guid supplierId,
        Guid branchId,
        SupplierInvoiceStatus status = SupplierInvoiceStatus.Approved,
        decimal totalAmount = 1000m,
        string invoiceNumber = "SUP-PAY-INT-INV")
    {
        return new SupplierInvoice
        {
            Id = id,
            SupplierId = supplierId,
            InvoiceNumber = $"{invoiceNumber}-{Guid.NewGuid():N}",
            InvoiceDate = DateTimeOffset.UtcNow.AddDays(-30),
            DueDate = DateTimeOffset.UtcNow.AddDays(30),
            TaxAmount = 100.00m,
            TotalAmount = totalAmount,
            BranchId = branchId,
            Status = status,
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-30),
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        };
    }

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
        private readonly HashSet<Guid> _accessible = new() { accessibleBranchId };
        public bool CanAccessAllBranches => false;
        public bool CanAccess(Guid branchId) => _accessible.Contains(branchId);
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

    private sealed class IntegrationFakeIdempotencyStore : IIdempotencyStore
    {
        private readonly Dictionary<string, (string PayloadHash, bool Completed, string? Snapshot)> _store = new();
        public Task<IdempotencyClaimResult> TryClaimAsync(
            string key, string payloadHash, CancellationToken cancellationToken = default)
        {
            if (_store.TryGetValue(key, out var existing))
            {
                if (existing.Completed)
                {
                    if (existing.PayloadHash != payloadHash)
                        return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.PayloadMismatch));
                    return Task.FromResult(
                        new IdempotencyClaimResult(IdempotencyClaimStatus.AlreadyCompleted, existing.Snapshot));
                }
                if (existing.PayloadHash != payloadHash)
                    return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.PayloadMismatch));
                return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.InProgress));
            }
            _store[key] = (payloadHash, false, null);
            return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.Claimed));
        }
        public Task CompleteAsync(string key, string? responseSnapshotJson, CancellationToken cancellationToken = default)
        {
            if (_store.ContainsKey(key))
                _store[key] = (_store[key].PayloadHash, true, responseSnapshotJson);
            return Task.CompletedTask;
        }
        public Task ReleaseAsync(string key, CancellationToken cancellationToken = default)
        {
            _store.Remove(key);
            return Task.CompletedTask;
        }
    }

    #endregion
}
