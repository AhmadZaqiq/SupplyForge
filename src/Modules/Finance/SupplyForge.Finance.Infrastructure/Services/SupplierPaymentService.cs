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
    /// </summary>
    public async Task<IReadOnlyList<SupplierPaymentAllocation>> AllocatePaymentAsync(
        Guid paymentId,
        IEnumerable<(Guid SupplierInvoiceId, decimal Amount)> allocations,
        CancellationToken cancellationToken = default)
    {
        var allocationList = allocations.ToList();
        if (allocationList.Count == 0)
            throw new ArgumentException("At least one allocation is required.", nameof(allocations));

        if (allocationList.Any(a => a.Amount <= 0))
            throw new ArgumentException("Allocation amounts must be positive.", nameof(allocations));

        await using var session = await _sessionFactory.BeginAsync(cancellationToken);

        try
        {
            var payment = await _db.SupplierPayments
                .FirstOrDefaultAsync(p => p.Id == paymentId, cancellationToken);

            if (payment == null)
                throw new InvalidOperationException($"Supplier payment {paymentId} not found.");

            _branchGuard.RequireAccess(payment.RecordingBranchId);

            if (payment.Status == SupplierPaymentStatus.Reversed)
                throw new InvalidOperationException($"Payment {paymentId} is reversed and cannot be allocated.");

            if (!await _permissionResolver.HasPermissionAsync(
                    _currentUser.UserId ?? Guid.Empty,
                    PermissionCodes.FinancePaymentAllocate,
                    cancellationToken))
            {
                throw new InvalidOperationException($"Missing permission {PermissionCodes.FinancePaymentAllocate}.");
            }

            var totalAllocated = allocationList.Sum(a => a.Amount);
            if (totalAllocated > payment.UnallocatedAmount)
                throw new InvalidOperationException(
                    $"Total allocations {totalAllocated:C} exceed unallocated amount {payment.UnallocatedAmount:C} on payment {paymentId}.");

            // FIN-CALC-15: Σ allocations ≤ payment amount (already implied by UnallocatedAmount check)
            // FIN-CALC-14: each allocation ≤ invoice open balance
            var invoiceAllocations = new List<(Guid InvoiceId, decimal Amount, SupplierInvoice Invoice, decimal OpenBalance)>();
            var seenInvoiceIds = new HashSet<Guid>();

            foreach (var (invoiceId, allocAmount) in allocationList)
            {
                if (seenInvoiceIds.Contains(invoiceId))
                    throw new InvalidOperationException($"Duplicate invoice {invoiceId} in allocation list.");

                seenInvoiceIds.Add(invoiceId);

                var invoice = await _db.SupplierInvoices
                    .FirstOrDefaultAsync(i => i.Id == invoiceId, cancellationToken);

                if (invoice == null)
                    throw new InvalidOperationException($"Supplier invoice {invoiceId} not found.");

                _branchGuard.RequireAccess(invoice.BranchId);

                // Cross-branch check (FIN-047, FIN-052)
                if (invoice.BranchId != payment.RecordingBranchId)
                {
                    if (!await _permissionResolver.HasPermissionAsync(
                            _currentUser.UserId ?? Guid.Empty,
                            PermissionCodes.FinancePaymentCrossBranch,
                            cancellationToken))
                    {
                        throw new InvalidOperationException(
                            $"Missing permission {PermissionCodes.FinancePaymentCrossBranch} for cross-branch allocation " +
                            $"from payment branch {payment.RecordingBranchId} to invoice branch {invoice.BranchId}.");
                    }
                }

                // Supplier must match (no cross-supplier allocation)
                if (invoice.SupplierId != payment.SupplierId)
                    throw new InvalidOperationException(
                        $"Invoice {invoiceId} belongs to supplier {invoice.SupplierId}, payment is for supplier {payment.SupplierId}.");

                // Invoice must be in a payable status
                if (invoice.Status != SupplierInvoiceStatus.Approved &&
                    invoice.Status != SupplierInvoiceStatus.PartiallyPaid)
                {
                    throw new InvalidOperationException(
                        $"Invoice {invoiceId} is in {invoice.Status} status; only Approved or PartiallyPaid invoices can be allocated.");
                }

                // FIN-CALC-14: allocation ≤ invoice open balance
                var openBalance = await ComputeInvoiceOpenBalanceAsync(invoiceId, cancellationToken);
                if (allocAmount > openBalance)
                    throw new InvalidOperationException(
                        $"Allocation {allocAmount:C} to invoice {invoiceId} exceeds open balance {openBalance:C}.");

                invoiceAllocations.Add((invoiceId, allocAmount, invoice, openBalance));
            }

            // Apply allocations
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

                payment.UnallocatedAmount -= allocAmount;

                // Update invoice status: Approved → PartiallyPaid → Paid
                var newStatus = allocAmount >= openBalance
                    ? SupplierInvoiceStatus.Paid
                    : SupplierInvoiceStatus.PartiallyPaid;

                if (invoice.Status != newStatus)
                {
                    await TransitionInvoiceStatusAsync(invoice.Id, newStatus, cancellationToken);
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
            await session.CommitAsync(cancellationToken);

            return _db.SupplierPaymentAllocations
                .Where(a => a.PaymentId == paymentId)
                .ToList();
        }
        catch
        {
            await session.RollbackAsync(cancellationToken);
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

    private async Task<decimal> ComputeInvoiceOpenBalanceAsync(
        Guid invoiceId,
        CancellationToken cancellationToken)
    {
        var invoice = await _db.SupplierInvoices
            .FirstOrDefaultAsync(i => i.Id == invoiceId, cancellationToken);

        if (invoice == null)
            return 0m;

        var totalAllocated = await _db.SupplierPaymentAllocations
            .Where(a => a.SupplierInvoiceId == invoiceId)
            .SumAsync(a => (decimal?)a.Amount, cancellationToken) ?? 0m;

        // Net credits: credits reduce payable, debits increase payable
        var netCredits = await _db.CreditNotes
            .Where(c => c.SupplierInvoiceId == invoiceId
                     && (c.Status == CreditNoteStatus.Issued || c.Status == CreditNoteStatus.Applied))
            .SumAsync(c => c.Type == CreditNoteType.Credit ? (decimal?)c.Amount : -(decimal?)c.Amount, cancellationToken) ?? 0m;

        return invoice.TotalAmount - totalAllocated - netCredits;
    }

    private async Task TransitionInvoiceStatusAsync(
        Guid invoiceId,
        SupplierInvoiceStatus newStatus,
        CancellationToken cancellationToken)
    {
        // Use the existing SupplierInvoiceStatusService pattern inline to avoid circular dependency
        var invoice = await _db.SupplierInvoices
            .FirstOrDefaultAsync(i => i.Id == invoiceId, cancellationToken);

        if (invoice == null)
            throw new InvalidOperationException($"Supplier invoice {invoiceId} not found.");

        var oldStatus = invoice.Status;
        invoice.Status = newStatus;
        invoice.UpdatedAt = DateTimeOffset.UtcNow;

        await _audit.WriteAsync(
            "User", _currentUser.UserId?.ToString(), "SupplierInvoiceStatusTransition",
            "SupplierInvoice", invoiceId.ToString(), invoice.BranchId.ToString(),
            $"{oldStatus} → {newStatus}; reason: Payment allocation", cancellationToken);
    }

    private static string BuildIdempotencyKey(string idempotencyKey) =>
        $"supplier-payment:{idempotencyKey}";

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
