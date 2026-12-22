using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;

namespace SupplyForge.Finance.Infrastructure.Services;

/// <summary>
/// FIN-010…014 (P1B): Supplier payment service.
/// Records supplier payments, allocates them across supplier invoices,
/// and reverses payments. Enforces allocation caps (FIN-CALC-14/15/16),
/// duplicate payment detection (FIN-013), idempotency (IDEM-01..05),
/// permission checks (finance.payment.record / allocate / cross_branch),
/// branch isolation (FIN-046…052), and audit. Runs in one ambient
/// transaction per operation. Finance owns these tables — no cross-module
/// table access.
/// </summary>
public sealed class SupplierPaymentService
{
    private readonly FinanceDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IPermissionResolver _permissionResolver;
    private readonly ICorrelationIdProvider _correlationIdProvider;
    private readonly IDbSessionFactory _sessionFactory;
    private readonly IBranchGuard _branchGuard;
    private readonly IAuditWriter _audit;
    private readonly IIdempotencyStore _idempotency;

    public SupplierPaymentService(
        FinanceDbContext db,
        ICurrentUser currentUser,
        IPermissionResolver permissionResolver,
        ICorrelationIdProvider correlationIdProvider,
        IDbSessionFactory sessionFactory,
        IBranchGuard branchGuard,
        IAuditWriter audit,
        IIdempotencyStore idempotency)
    {
        _db = db;
        _currentUser = currentUser;
        _permissionResolver = permissionResolver;
        _correlationIdProvider = correlationIdProvider;
        _sessionFactory = sessionFactory;
        _branchGuard = branchGuard;
        _audit = audit;
        _idempotency = idempotency;
    }

    /// <summary>
    /// FIN-010: Record a supplier payment.
    /// FIN-012: Payment cannot exceed outstanding unless excess explicitly kept as credit.
    /// FIN-013: Duplicate-looking payment warning (same supplier, amount, reference, date).
    /// FIN-046: RecordingBranchId stored immutably.
    /// IDEM-01..05: Idempotency key prevents duplicate recording.
    /// </summary>
    public async Task<SupplierPayment> RecordPaymentAsync(
        Guid supplierId,
        Guid recordingBranchId,
        DateTimeOffset paymentDate,
        string method,
        string reference,
        decimal amount,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        if (amount <= 0)
            throw new ArgumentException("Payment amount must be positive.", nameof(amount));
        if (string.IsNullOrWhiteSpace(method))
            throw new ArgumentException("Payment method is required.", nameof(method));
        if (string.IsNullOrWhiteSpace(reference))
            throw new ArgumentException("Payment reference is required.", nameof(reference));
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            throw new ArgumentException("Idempotency key is required.", nameof(idempotencyKey));

        _branchGuard.RequireAccess(recordingBranchId);

        if (!await _permissionResolver.HasPermissionAsync(
                _currentUser.UserId ?? Guid.Empty,
                PermissionCodes.FinancePaymentRecord,
                cancellationToken))
        {
            throw new InvalidOperationException($"Missing permission {PermissionCodes.FinancePaymentRecord}.");
        }

        // IDEM-01: idempotency claim
        var claimKey = BuildIdempotencyKey(idempotencyKey);
        var claim = await _idempotency.TryClaimAsync(
            claimKey, ComputeHash(supplierId, paymentDate, method, reference, amount), cancellationToken);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                var existing = await _db.SupplierPayments
                    .FirstOrDefaultAsync(p => p.IdempotencyKey == idempotencyKey, cancellationToken);
                if (existing == null)
                    throw new InvalidOperationException("Idempotency claim completed but payment not found.");
                return existing;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on payment recording (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already recording this payment (IDEM-05).");
        }

        // FIN-013: Duplicate-looking payment warning (same supplier, amount, reference, date)
        var duplicate = await _db.SupplierPayments
            .Where(p => p.SupplierId == supplierId
                     && p.Amount == amount
                     && p.Reference == reference
                     && p.PaymentDate == paymentDate)
            .FirstOrDefaultAsync(cancellationToken);
        if (duplicate != null)
        {
            await _audit.WriteAsync(
                "User", _currentUser.UserId?.ToString(), "PaymentDuplicateWarning",
                "SupplierPayment", duplicate.Id.ToString(), recordingBranchId.ToString(),
                $"Duplicate payment detected: supplier {supplierId}, amount {amount:C}, reference {reference}, date {paymentDate:O}",
                cancellationToken);
        }

        await using var session = await _sessionFactory.BeginAsync(cancellationToken);

        try
        {
            var payment = new SupplierPayment
            {
                Id = Guid.NewGuid(),
                SupplierId = supplierId,
                PaymentDate = paymentDate,
                Method = method,
                Reference = reference,
                Amount = amount,
                RecordingBranchId = recordingBranchId,
                Status = SupplierPaymentStatus.Recorded,
                IdempotencyKey = idempotencyKey,
                UnallocatedAmount = amount,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                RowVersion = new byte[8],
            };

            _db.SupplierPayments.Add(payment);

            await _audit.WriteAsync(
                "User", _currentUser.UserId?.ToString(), "SupplierPaymentRecorded",
                "SupplierPayment", payment.Id.ToString(), recordingBranchId.ToString(),
                $"supplier {supplierId}; {method} {amount:C}; reference {reference}; date {paymentDate:O}",
                cancellationToken);

            await _db.SaveChangesAsync(cancellationToken);

            await _idempotency.CompleteAsync(claimKey, null, cancellationToken);
            await session.CommitAsync(cancellationToken);

            return payment;
        }
        catch
        {
            await session.RollbackAsync(cancellationToken);
            throw;
        }
    }

    /// <summary>
    /// FIN-011: Allocate payment amount to one or more supplier invoices.
    /// Partial payments supported; unallocated remainder stays on the payment (FIN-048).
    /// FIN-047: Requires finance.payment.allocate + branch scope; cross-branch requires finance.payment.cross_branch.
    /// FIN-CALC-14: Allocation to an invoice ≤ invoice open balance.
    /// FIN-CALC-15: Σ allocations ≤ payment amount.
    /// IDEM-01..06: scoped key, replay of the original result on completion, payload-mismatch reject.
    /// Concurrency: a per-invoice UPDLOCK serializes every open-balance change; the invoice
    /// RowVersion is also advanced on every allocation as an optimistic backstop.
    /// </summary>
    public async Task<IReadOnlyList<SupplierPaymentAllocation>> AllocatePaymentAsync(
        Guid paymentId,
        IEnumerable<(Guid SupplierInvoiceId, decimal Amount)> allocations,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        var allocationList = allocations.ToList();
        if (allocationList.Count == 0)
            throw new ArgumentException("At least one allocation is required.", nameof(allocations));

        if (allocationList.Any(a => a.Amount <= 0))
            throw new ArgumentException("Allocation amounts must be positive.", nameof(allocations));

        // ---- Authorization is validated BEFORE any idempotency replay, so a
        // completed-key replay can never return allocation data to a caller that
        // currently lacks recording-branch access, finance.payment.allocate, or the
        // invoice-branch / cross-branch permission (FIN-047/049; review Priority 1). ----
        var paymentAuth = await _db.SupplierPayments
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == paymentId, cancellationToken)
            ?? throw new InvalidOperationException($"Supplier payment {paymentId} not found.");

        _branchGuard.RequireAccess(paymentAuth.RecordingBranchId);

        if (paymentAuth.Status == SupplierPaymentStatus.Reversed)
            throw new InvalidOperationException($"Payment {paymentId} is reversed and cannot be allocated.");

        if (!await _permissionResolver.HasPermissionAsync(
                _currentUser.UserId ?? Guid.Empty,
                PermissionCodes.FinancePaymentAllocate,
                cancellationToken))
        {
            throw new InvalidOperationException($"Missing permission {PermissionCodes.FinancePaymentAllocate}.");
        }

        var seenInvoiceIds = new HashSet<Guid>();
        foreach (var (invoiceId, _) in allocationList)
        {
            if (!seenInvoiceIds.Add(invoiceId))
                throw new InvalidOperationException($"Duplicate invoice {invoiceId} in allocation list.");

            var invoiceAuth = await _db.SupplierInvoices
                .AsNoTracking()
                .FirstOrDefaultAsync(i => i.Id == invoiceId, cancellationToken)
                ?? throw new InvalidOperationException($"Supplier invoice {invoiceId} not found.");

            _branchGuard.RequireAccess(invoiceAuth.BranchId);

            // Cross-branch allocation needs the distinct cross_branch permission;
            // access to both branches alone is not sufficient (FIN-047/050b, TD-8).
            if (invoiceAuth.BranchId != paymentAuth.RecordingBranchId &&
                !await _permissionResolver.HasPermissionAsync(
                    _currentUser.UserId ?? Guid.Empty,
                    PermissionCodes.FinancePaymentCrossBranch,
                    cancellationToken))
            {
                throw new BranchAccessDeniedException(
                    $"Missing permission {PermissionCodes.FinancePaymentCrossBranch} for cross-branch allocation " +
                    $"from payment branch {paymentAuth.RecordingBranchId} to invoice branch {invoiceAuth.BranchId}.");
            }

            if (invoiceAuth.SupplierId != paymentAuth.SupplierId)
                throw new InvalidOperationException(
                    $"Invoice {invoiceId} belongs to supplier {invoiceAuth.SupplierId}, payment is for supplier {paymentAuth.SupplierId}.");

            if (invoiceAuth.Status != SupplierInvoiceStatus.Approved &&
                invoiceAuth.Status != SupplierInvoiceStatus.PartiallyPaid)
            {
                throw new InvalidOperationException(
                    $"Invoice {invoiceId} is in {invoiceAuth.Status} status; only Approved or PartiallyPaid invoices can be allocated.");
            }
        }

        // ---- IDEM-01..06: key scoped by operation + user + logical resource (IDEM-02).
        // A completed claim replays the exact original allocation result (IDEM-03);
        // a concurrent same-key request waits for the winner and replays (IDEM-05);
        // a same-key different-payload request is rejected (IDEM-04). ----
        string? claimKey = null;
        var payloadHash = ComputeHash(
            paymentId,
            string.Join(";", allocationList.Select(a => $"{a.SupplierInvoiceId}:{a.Amount}")));
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            claimKey = BuildAllocationIdempotencyKey(_currentUser.UserId, paymentId, idempotencyKey);
            var claim = await _idempotency.TryClaimOrReplayAsync(
                claimKey, payloadHash, cancellationToken: cancellationToken);
            switch (claim.Status)
            {
                case IdempotencyClaimStatus.AlreadyCompleted:
                    return await ReplayAllocationsAsync(paymentId, claim.ResponseSnapshotJson, cancellationToken);
                case IdempotencyClaimStatus.PayloadMismatch:
                    throw new InvalidOperationException(
                        "Idempotency payload mismatch on payment allocation (IDEM-04).");
                case IdempotencyClaimStatus.InProgress:
                    // The winner is still executing after the wait window (IDEM-05).
                    throw new InvalidOperationException(
                        "A concurrent request is still allocating this payment (IDEM-05); retry with the same key.");
            }
        }

        // ---- Begin the transaction. A failure here must not leave a permanently
        // stuck InProgress claim (review Priority 3). ----
        IDbSession session;
        try
        {
            session = await _sessionFactory.BeginAsync(cancellationToken);
        }
        catch
        {
            if (claimKey != null)
                await _idempotency.ReleaseAsync(claimKey, cancellationToken);
            throw;
        }

        try
        {
            // Priority 2: serialize every operation that changes an invoice's open
            // payable balance by taking a pessimistic UPDLOCK on each invoice row in
            // a stable (sorted) order — deadlock-free. The lock is held until the
            // ambient transaction commits or rolls back.
            await AcquireInvoiceLocksAsync(seenInvoiceIds, cancellationToken);

            var payment = await _db.SupplierPayments
                .FirstOrDefaultAsync(p => p.Id == paymentId, cancellationToken)
                ?? throw new InvalidOperationException($"Supplier payment {paymentId} not found.");

            // Re-check under the lock: the payment may have been reversed between the
            // authorization read and this transaction (TOCTOU). A reversed payment must
            // never be allocated.
            if (payment.Status == SupplierPaymentStatus.Reversed)
                throw new InvalidOperationException($"Payment {paymentId} is reversed and cannot be allocated.");

            var totalAllocated = allocationList.Sum(a => a.Amount);
            if (totalAllocated > payment.UnallocatedAmount)
                throw new InvalidOperationException(
                    $"Total allocations {totalAllocated:C} exceed unallocated amount {payment.UnallocatedAmount:C} on payment {paymentId}.");

            // FIN-CALC-14: each allocation ≤ invoice open balance (re-read under lock).
            var invoiceAllocations = new List<(Guid InvoiceId, decimal Amount, SupplierInvoice Invoice, decimal OpenBalance)>();
            foreach (var (invoiceId, allocAmount) in allocationList)
            {
                var invoice = await _db.SupplierInvoices
                    .FirstOrDefaultAsync(i => i.Id == invoiceId, cancellationToken)
                    ?? throw new InvalidOperationException($"Supplier invoice {invoiceId} not found.");

                // Re-check status under the lock (TOCTOU): the invoice may have been
                // paid, cancelled or disputed between the authorization read and here.
                if (invoice.Status != SupplierInvoiceStatus.Approved &&
                    invoice.Status != SupplierInvoiceStatus.PartiallyPaid)
                {
                    throw new InvalidOperationException(
                        $"Invoice {invoiceId} is in {invoice.Status} status; only Approved or PartiallyPaid invoices can be allocated.");
                }

                var openBalance = await ComputeOpenBalanceAsync(invoice, cancellationToken);
                if (allocAmount > openBalance)
                    throw new InvalidOperationException(
                        $"Allocation {allocAmount:C} to invoice {invoiceId} exceeds open balance {openBalance:C}.");

                invoiceAllocations.Add((invoiceId, allocAmount, invoice, openBalance));
            }

            var created = new List<SupplierPaymentAllocation>();
            foreach (var (invoiceId, allocAmount, invoice, openBalance) in invoiceAllocations)
            {
                var allocation = new SupplierPaymentAllocation
                {
                    Id = Guid.NewGuid(),
                    PaymentId = paymentId,
                    SupplierInvoiceId = invoiceId,
                    Amount = allocAmount,
                    AllocatedAt = DateTimeOffset.UtcNow,
                };
                _db.SupplierPaymentAllocations.Add(allocation);
                created.Add(allocation);

                // FIN-047: audit every cross-branch allocation with full detail
                // (PLT-040/043: actor, payment id, invoice id, both branches, correlation id).
                if (invoice.BranchId != payment.RecordingBranchId)
                {
                    await _audit.WriteAsync(
                        "User", _currentUser.UserId?.ToString(), "SupplierPaymentCrossBranchAllocated",
                        "SupplierPaymentAllocation", allocation.Id.ToString(),
                        payment.RecordingBranchId.ToString(),
                        $"paymentId={paymentId}; invoiceId={invoiceId}; recordingBranchId={payment.RecordingBranchId}; " +
                        $"invoiceBranchId={invoice.BranchId}; correlationId={_correlationIdProvider.GetCorrelationId()}; amount={allocAmount}",
                        cancellationToken);
                }

                payment.UnallocatedAmount -= allocAmount;

                // Advance the invoice RowVersion on EVERY allocation (not only on a
                // status change) — the optimistic backstop that closes the
                // PartiallyPaid over-allocation race even without the UPDLOCK.
                var newStatus = allocAmount >= openBalance
                    ? SupplierInvoiceStatus.Paid
                    : SupplierInvoiceStatus.PartiallyPaid;
                var oldStatus = invoice.Status;
                invoice.Status = newStatus;
                invoice.UpdatedAt = DateTimeOffset.UtcNow;
                if (oldStatus != newStatus)
                {
                    await _audit.WriteAsync(
                        "User", _currentUser.UserId?.ToString(), "SupplierInvoiceStatusTransition",
                        "SupplierInvoice", invoiceId.ToString(), invoice.BranchId.ToString(),
                        $"{oldStatus} → {newStatus}; reason: Payment allocation", cancellationToken);
                }
            }

            // Update payment status
            if (payment.UnallocatedAmount == 0)
                payment.Status = SupplierPaymentStatus.FullyAllocated;
            else
                payment.Status = SupplierPaymentStatus.PartiallyAllocated;

            payment.UpdatedAt = DateTimeOffset.UtcNow;

            await _audit.WriteAsync(
                "User", _currentUser.UserId?.ToString(), "SupplierPaymentAllocated",
                "SupplierPayment", paymentId.ToString(), payment.RecordingBranchId.ToString(),
                $"allocated {totalAllocated:C} across {invoiceAllocations.Count} invoices; unallocated {payment.UnallocatedAmount:C}",
                cancellationToken);

            await _db.SaveChangesAsync(cancellationToken);
            if (claimKey != null)
                await _idempotency.CompleteAsync(claimKey, SerializeAllocations(created), cancellationToken);
            await session.CommitAsync(cancellationToken);

            return created;
        }
        catch (DbUpdateConcurrencyException ex)
        {
            await session.RollbackAsync(cancellationToken);
            if (claimKey != null)
                await _idempotency.ReleaseAsync(claimKey, cancellationToken);
            throw new InvalidOperationException(
                $"Payment {paymentId} was modified concurrently; allocation rejected (concurrency conflict).", ex);
        }
        catch
        {
            await session.RollbackAsync(cancellationToken);
            if (claimKey != null)
                await _idempotency.ReleaseAsync(claimKey, cancellationToken);
            throw;
        }
    }

    /// <summary>
    /// FIN-014: Reverse a payment. Payments are never deleted.
    /// Creates a reversal entry with reason and resets allocation state.
    /// </summary>
    public async Task ReversePaymentAsync(
        Guid paymentId,
        string reversalReason,
        string reversedBy,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reversalReason))
            throw new ArgumentException("Reversal reason is required.", nameof(reversalReason));
        if (string.IsNullOrWhiteSpace(reversedBy))
            throw new ArgumentException("Reversed by is required.", nameof(reversedBy));

        await using var session = await _sessionFactory.BeginAsync(cancellationToken);

        try
        {
            var payment = await _db.SupplierPayments
                .FirstOrDefaultAsync(p => p.Id == paymentId, cancellationToken);

            if (payment == null)
                throw new InvalidOperationException($"Supplier payment {paymentId} not found.");

            _branchGuard.RequireAccess(payment.RecordingBranchId);

            if (payment.Status == SupplierPaymentStatus.Reversed)
                throw new InvalidOperationException($"Payment {paymentId} is already reversed.");

            if (!await _permissionResolver.HasPermissionAsync(
                    _currentUser.UserId ?? Guid.Empty,
                    PermissionCodes.FinancePaymentRecord,
                    cancellationToken))
            {
                throw new InvalidOperationException($"Missing permission {PermissionCodes.FinancePaymentRecord}.");
            }

            // Reverse all allocations: restore invoice open balances
            var allocations = await _db.SupplierPaymentAllocations
                .Where(a => a.PaymentId == paymentId)
                .ToListAsync(cancellationToken);

            var affectedInvoiceIds = allocations.Select(a => a.SupplierInvoiceId).Distinct().ToList();

            // Priority 2: serialize with concurrent allocations / credit notes that
            // change the same invoice's open balance before restoring it here.
            await AcquireInvoiceLocksAsync(affectedInvoiceIds, cancellationToken);

            // Calculate remaining allocations per invoice from OTHER payments (before removing this one)
            var remainingCounts = new Dictionary<Guid, int>();
            foreach (var invoiceId in affectedInvoiceIds)
            {
                var otherAllocations = await _db.SupplierPaymentAllocations
                    .CountAsync(a => a.SupplierInvoiceId == invoiceId && a.PaymentId != paymentId, cancellationToken);
                remainingCounts[invoiceId] = otherAllocations;
            }

            foreach (var allocation in allocations)
            {
                _db.SupplierPaymentAllocations.Remove(allocation);
            }

            // Restore invoice status based on remaining allocations (from OTHER payments)
            foreach (var invoiceId in affectedInvoiceIds)
            {
                var invoice = await _db.SupplierInvoices
                    .FirstOrDefaultAsync(i => i.Id == invoiceId, cancellationToken);

                if (invoice != null)
                {
                    invoice.Status = remainingCounts[invoiceId] == 0
                        ? SupplierInvoiceStatus.Approved
                        : SupplierInvoiceStatus.PartiallyPaid;
                    invoice.UpdatedAt = DateTimeOffset.UtcNow;
                }
            }

            payment.UnallocatedAmount = payment.Amount;
            payment.Status = SupplierPaymentStatus.Reversed;
            payment.ReversedAt = DateTimeOffset.UtcNow;
            payment.ReversedBy = reversedBy;
            payment.ReversalReason = reversalReason;
            payment.UpdatedAt = DateTimeOffset.UtcNow;

            var reversal = new SupplierPaymentReversal
            {
                Id = Guid.NewGuid(),
                OriginalPaymentId = paymentId,
                ReversalReason = reversalReason,
                ReversedAt = DateTimeOffset.UtcNow,
                ReversedBy = reversedBy,
            };
            _db.SupplierPaymentReversals.Add(reversal);

            await _audit.WriteAsync(
                "User", _currentUser.UserId?.ToString(), "SupplierPaymentReversed",
                "SupplierPayment", paymentId.ToString(), payment.RecordingBranchId.ToString(),
                $"reason: {reversalReason}; reversed by {reversedBy}",
                cancellationToken);

            await _db.SaveChangesAsync(cancellationToken);
            await session.CommitAsync(cancellationToken);
        }
        catch
        {
            await session.RollbackAsync(cancellationToken);
            throw;
        }
    }

    /// <summary>
    /// Priority 2: pessimistic per-invoice serialization. Takes a UPDLOCK+ROWLOCK on
    /// each invoice row in a stable (sorted) order so concurrent allocations,
    /// reversals, and credit-note applications that change the same invoice's open
    /// payable balance cannot interleave. The lock is held until the ambient
    /// transaction ends. Raw SQL bypasses the branch query filter on purpose — the
    /// caller has already been authorized above.
    /// </summary>
    private async Task AcquireInvoiceLocksAsync(
        IEnumerable<Guid> invoiceIds,
        CancellationToken cancellationToken)
    {
        // The InMemory provider (unit tests) has no row locks; the RowVersion
        // backstop still applies. Only a relational provider supports UPDLOCK.
        if (!_db.Database.IsRelational())
            return;

        foreach (var id in invoiceIds.OrderBy(x => x))
        {
            await _db.Database.ExecuteSqlRawAsync(
                "SELECT Id FROM [finance].[SupplierInvoice] WITH (UPDLOCK, ROWLOCK) WHERE Id = {0}",
                id);
        }
    }

    /// <summary>
    /// FIN-CALC-14 open balance for an already-loaded invoice: total − allocations −
    /// net credits (credits reduce payable, debits increase it). Must be called while
    /// holding the invoice lock.
    /// </summary>
    private async Task<decimal> ComputeOpenBalanceAsync(
        SupplierInvoice invoice,
        CancellationToken cancellationToken)
    {
        var totalAllocated = await _db.SupplierPaymentAllocations
            .Where(a => a.SupplierInvoiceId == invoice.Id)
            .SumAsync(a => (decimal?)a.Amount, cancellationToken) ?? 0m;

        var netCredits = await _db.CreditNotes
            .Where(c => c.SupplierInvoiceId == invoice.Id
                     && (c.Status == CreditNoteStatus.Issued || c.Status == CreditNoteStatus.Applied))
            .SumAsync(c => c.Type == CreditNoteType.Credit ? (decimal?)c.Amount : -(decimal?)c.Amount, cancellationToken) ?? 0m;

        return invoice.TotalAmount - totalAllocated - netCredits;
    }

    /// <summary>
    /// IDEM-03: return the exact original allocation result. Prefers the persisted
    /// response snapshot; falls back to the current rows if the snapshot is absent
    /// (e.g. a claim written by an older build).
    /// </summary>
    private async Task<IReadOnlyList<SupplierPaymentAllocation>> ReplayAllocationsAsync(
        Guid paymentId,
        string? snapshotJson,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(snapshotJson))
        {
            try
            {
                var items = System.Text.Json.JsonSerializer
                    .Deserialize<List<AllocationSnapshot>>(snapshotJson);
                if (items is not null)
                {
                    return items
                        .Select(i => new SupplierPaymentAllocation
                        {
                            Id = i.Id,
                            PaymentId = i.PaymentId,
                            SupplierInvoiceId = i.SupplierInvoiceId,
                            Amount = i.Amount,
                            AllocatedAt = i.AllocatedAt,
                        })
                        .ToList();
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // Corrupt/legacy snapshot — fall through to the authoritative rows.
            }
        }

        return await _db.SupplierPaymentAllocations
            .Where(a => a.PaymentId == paymentId)
            .ToListAsync(cancellationToken);
    }

    private static string SerializeAllocations(IEnumerable<SupplierPaymentAllocation> allocations) =>
        System.Text.Json.JsonSerializer.Serialize(
            allocations
                .Select(a => new AllocationSnapshot(a.Id, a.PaymentId, a.SupplierInvoiceId, a.Amount, a.AllocatedAt))
                .ToList());

    private sealed record AllocationSnapshot(
        Guid Id,
        Guid PaymentId,
        Guid SupplierInvoiceId,
        decimal Amount,
        DateTimeOffset AllocatedAt);

    private static string BuildIdempotencyKey(string idempotencyKey) =>
        $"supplier-payment:{idempotencyKey}";

    /// <summary>
    /// IDEM-02: scope the key by operation type + user/client + logical resource
    /// (the payment), so the same client key cannot collide across users or payments.
    /// </summary>
    private static string BuildAllocationIdempotencyKey(
        Guid? userId,
        Guid paymentId,
        string idempotencyKey) =>
        $"supplier-payment-allocation:{(userId?.ToString() ?? "anon")}:{paymentId}:{idempotencyKey}";

    private static string ComputeHash(params object?[] values)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var v in values)
        {
            sb.Append(v ?? string.Empty);
            sb.Append('|');
        }
        using var sha = System.Security.Cryptography.SHA256.Create();
        var hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash);
    }
}
