using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;

namespace SupplyForge.Finance.Infrastructure.Services;

/// <summary>
/// FIN-030 (P1B): Customer payment service (AR).
/// Records a payment received from a customer (manual path; provider events are P2
/// FIN-032). An overpayment is kept as customer credit on the payment
/// (<see cref="CustomerPayment.UnallocatedAmount"/>) until customer invoices (FIN-020)
/// exist to allocate against. Payments are never deleted — reversal creates a
/// reversal entry (FIN-030 AR reversal; PRD FIN-014 states the same rule AP-side).
/// Idempotent (IDEM-01..07), audited, branch-safe (BRN-010), and
/// transactional (MOD-TXN-01). Finance owns this table — no cross-module table access.
/// <para>
/// Allocation to customer invoices (FIN-020 INC4, FIN-030 allocation leg)
/// reduces <see cref="CustomerPayment.UnallocatedAmount"/> in the same TXN and
/// advances the invoice Issued → PartiallyPaid → Paid (FIN-022).
/// </para>
/// </summary>
public sealed class CustomerPaymentService
{
    private readonly FinanceDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IPermissionResolver _permissionResolver;
    private readonly ICorrelationIdProvider _correlationIdProvider;
    private readonly IDbSessionFactory _sessionFactory;
    private readonly IBranchGuard _branchGuard;
    private readonly IAuditWriter _audit;
    private readonly IIdempotencyStore _idempotency;

    public CustomerPaymentService(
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
    /// FIN-030: record a customer payment. The full amount starts as unallocated
    /// customer credit on the payment; allocation to customer invoices (FIN-020) reduces it.
    /// FIN-013: a duplicate-looking payment (same customer, amount, reference, date) is
    /// warned (audited), not blocked. IDEM-01..07: idempotent by a scoped key.
    /// </summary>
    public async Task<CustomerPayment> RecordPaymentAsync(
        Guid customerId,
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
        if (idempotencyKey.Length > 100)
            throw new ArgumentException("Idempotency key must be 100 characters or fewer.", nameof(idempotencyKey));

        _branchGuard.RequireAccess(recordingBranchId);

        if (!await _permissionResolver.HasPermissionAsync(
                _currentUser.UserId ?? Guid.Empty,
                PermissionCodes.FinancePaymentRecord,
                cancellationToken))
        {
            throw new InvalidOperationException($"Missing permission {PermissionCodes.FinancePaymentRecord}.");
        }

        // IDEM-01..06: scoped key (operation + user + logical resource = customer).
        var claimKey = BuildRecordIdempotencyKey(_currentUser.UserId, customerId, idempotencyKey);
        var payloadHash = ComputeHash(customerId, paymentDate, method, reference, amount);
        var claim = await _idempotency.TryClaimOrReplayAsync(
            claimKey, payloadHash, cancellationToken: cancellationToken);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                var existing = await _db.CustomerPayments
                    .FirstOrDefaultAsync(p => p.IdempotencyKey == claimKey, cancellationToken);
                if (existing == null)
                    throw new InvalidOperationException("Idempotency claim completed but payment not found.");
                return existing;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on payment recording (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is still recording this payment (IDEM-05); retry with the same key.");
        }

        // FIN-013: duplicate-looking payment warning (same customer, amount, reference, date).
        var duplicate = await _db.CustomerPayments
            .Where(p => p.CustomerId == customerId
                     && p.Amount == amount
                     && p.Reference == reference
                     && p.PaymentDate == paymentDate
                     && p.Status != CustomerPaymentStatus.Reversed)
            .FirstOrDefaultAsync(cancellationToken);
        if (duplicate != null)
        {
            await _audit.WriteAsync(
                "User", _currentUser.UserId?.ToString(), "PaymentDuplicateWarning",
                "CustomerPayment", duplicate.Id.ToString(), recordingBranchId.ToString(),
                $"Duplicate payment detected: customer {customerId}, amount {amount:C}, reference {reference}, date {paymentDate:O}; correlationId={_correlationIdProvider.GetCorrelationId()}",
                cancellationToken);
        }

        IDbSession session;
        try
        {
            session = await _sessionFactory.BeginAsync(cancellationToken);
        }
        catch
        {
            await _idempotency.ReleaseAsync(claimKey, cancellationToken);
            throw;
        }

        try
        {
            var payment = new CustomerPayment
            {
                Id = Guid.NewGuid(),
                CustomerId = customerId,
                PaymentDate = paymentDate,
                Method = method,
                Reference = reference,
                Amount = amount,
                RecordingBranchId = recordingBranchId,
                Status = CustomerPaymentStatus.Recorded,
                IdempotencyKey = claimKey,
                // FIN-030: overpayment is customer credit on the payment.
                UnallocatedAmount = amount,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                RowVersion = new byte[8],
            };

            _db.CustomerPayments.Add(payment);

            await _audit.WriteAsync(
                "User", _currentUser.UserId?.ToString(), "CustomerPaymentRecorded",
                "CustomerPayment", payment.Id.ToString(), recordingBranchId.ToString(),
                $"customer {customerId}; {method} {amount:C}; reference {reference}; date {paymentDate:O}; correlationId={_correlationIdProvider.GetCorrelationId()}",
                cancellationToken);

            await _db.SaveChangesAsync(cancellationToken);
            await _idempotency.CompleteAsync(claimKey, null, cancellationToken);
            await session.CommitAsync(cancellationToken);

            return payment;
        }
        catch (DbUpdateConcurrencyException ex)
        {
            await session.RollbackAsync(cancellationToken);
            await _idempotency.ReleaseAsync(claimKey, cancellationToken);
            throw new InvalidOperationException(
                $"Customer payment {customerId} was modified concurrently; recording rejected (concurrency conflict).", ex);
        }
        catch
        {
            await session.RollbackAsync(cancellationToken);
            await _idempotency.ReleaseAsync(claimKey, cancellationToken);
            throw;
        }
    }

    /// <summary>
    /// FIN-030 allocation leg (FIN-020 INC4): allocate
    /// <see cref="CustomerPayment.UnallocatedAmount"/> to one or more
    /// <see cref="CustomerInvoice"/>s. Partial allocation supported; the
    /// remainder stays unallocated on the payment (never silent overpay).
    /// FIN-CALC-14: each allocation ≤ invoice open balance (total − allocations
    /// − credit notes; the credit-note term is reserved at 0 until FIN-025).
    /// FIN-CALC-15: Σ allocations ≤ unallocated amount. Invoice status moves
    /// only forward (Issued → PartiallyPaid → Paid, FIN-022). Exposure:
    /// OutstandingInvoices decrements by the allocated total in the same TXN.
    /// FIN-047: requires finance.payment.allocate + branch scope; cross-branch
    /// (invoice branch ≠ recording branch) additionally requires
    /// finance.payment.cross_branch and is audited with both branch ids.
    /// IDEM-01..06: scoped key, replay of the original result on completion,
    /// payload-mismatch reject (same pattern as SupplierPaymentService).
    /// </summary>
    public async Task<IReadOnlyList<CustomerPaymentAllocation>> AllocateAsync(
        Guid paymentId,
        IEnumerable<(Guid CustomerInvoiceId, decimal Amount)> allocations,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        var allocationList = allocations.ToList();
        if (allocationList.Count == 0)
            throw new ArgumentException("At least one allocation is required.", nameof(allocations));

        if (allocationList.Any(a => a.Amount <= 0))
            throw new ArgumentException("Allocation amounts must be positive.", nameof(allocations));

        // ---- Authorization BEFORE any idempotency replay (FIN-047): a completed
        // replay must never return allocation data to a caller that currently
        // lacks recording-branch access, finance.payment.allocate, or the
        // invoice-branch / cross-branch permission. ----
        var paymentAuth = await _db.CustomerPayments
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == paymentId, cancellationToken)
            ?? throw new InvalidOperationException($"Customer payment {paymentId} not found.");

        _branchGuard.RequireAccess(paymentAuth.RecordingBranchId);

        if (paymentAuth.Status == CustomerPaymentStatus.Reversed)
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

            var invoiceAuth = await _db.CustomerInvoices
                .AsNoTracking()
                .FirstOrDefaultAsync(i => i.Id == invoiceId, cancellationToken)
                ?? throw new InvalidOperationException($"Customer invoice {invoiceId} not found.");

            _branchGuard.RequireAccess(invoiceAuth.BranchId);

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

            if (invoiceAuth.CustomerId != paymentAuth.CustomerId)
                throw new InvalidOperationException(
                    $"Invoice {invoiceId} belongs to customer {invoiceAuth.CustomerId}, payment is for customer {paymentAuth.CustomerId}.");

            if (invoiceAuth.Status != CustomerInvoiceStatus.Issued &&
                invoiceAuth.Status != CustomerInvoiceStatus.PartiallyPaid)
            {
                throw new InvalidOperationException(
                    $"Invoice {invoiceId} is in {invoiceAuth.Status} status; only Issued or PartiallyPaid invoices can be allocated.");
            }
        }

        // ---- IDEM-01..06: scoped key, replay original result, mismatch reject. ----
        string? claimKey = null;
        var payloadHash = ComputeHash(
            paymentId,
            string.Join(";", allocationList.Select(a => $"{a.CustomerInvoiceId}:{a.Amount}")));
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
                        "Idempotency payload mismatch on customer payment allocation (IDEM-04).");
                case IdempotencyClaimStatus.InProgress:
                    throw new InvalidOperationException(
                        "A concurrent request is still allocating this payment (IDEM-05); retry with the same key.");
            }
        }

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
            await AcquireInvoiceLocksAsync(seenInvoiceIds, cancellationToken);

            var payment = await _db.CustomerPayments
                .FirstOrDefaultAsync(p => p.Id == paymentId, cancellationToken)
                ?? throw new InvalidOperationException($"Customer payment {paymentId} not found.");

            if (payment.Status == CustomerPaymentStatus.Reversed)
                throw new InvalidOperationException($"Payment {paymentId} is reversed and cannot be allocated.");

            var totalAllocated = allocationList.Sum(a => a.Amount);
            if (totalAllocated > payment.UnallocatedAmount)
                throw new InvalidOperationException(
                    $"Total allocations {totalAllocated:C} exceed unallocated amount {payment.UnallocatedAmount:C} on payment {paymentId}.");

            var invoiceAllocations = new List<(Guid InvoiceId, decimal Amount, CustomerInvoice Invoice, decimal OpenBalance)>();
            foreach (var (invoiceId, allocAmount) in allocationList)
            {
                var invoice = await _db.CustomerInvoices
                    .FirstOrDefaultAsync(i => i.Id == invoiceId, cancellationToken)
                    ?? throw new InvalidOperationException($"Customer invoice {invoiceId} not found.");

                if (invoice.Status != CustomerInvoiceStatus.Issued &&
                    invoice.Status != CustomerInvoiceStatus.PartiallyPaid)
                {
                    throw new InvalidOperationException(
                        $"Invoice {invoiceId} is in {invoice.Status} status; only Issued or PartiallyPaid invoices can be allocated.");
                }

                var openBalance = await ComputeOpenBalanceAsync(invoice, cancellationToken);
                if (allocAmount > openBalance)
                    throw new InvalidOperationException(
                        $"Allocation {allocAmount:C} to invoice {invoiceId} exceeds open balance {openBalance:C} (FIN-CALC-14).");

                invoiceAllocations.Add((invoiceId, allocAmount, invoice, openBalance));
            }

            var created = new List<CustomerPaymentAllocation>();
            foreach (var (invoiceId, allocAmount, invoice, openBalance) in invoiceAllocations)
            {
                var allocation = new CustomerPaymentAllocation
                {
                    Id = Guid.NewGuid(),
                    PaymentId = paymentId,
                    CustomerInvoiceId = invoiceId,
                    RecordingBranchId = payment.RecordingBranchId,
                    InvoiceBranchId = invoice.BranchId,
                    Amount = allocAmount,
                    AllocatedAt = DateTimeOffset.UtcNow,
                };
                _db.CustomerPaymentAllocations.Add(allocation);
                created.Add(allocation);

                if (invoice.BranchId != payment.RecordingBranchId)
                {
                    await _audit.WriteAsync(
                        "User", _currentUser.UserId?.ToString(), "CustomerPaymentCrossBranchAllocated",
                        "CustomerPaymentAllocation", allocation.Id.ToString(),
                        payment.RecordingBranchId.ToString(),
                        $"paymentId={paymentId}; invoiceId={invoiceId}; recordingBranchId={payment.RecordingBranchId}; " +
                        $"invoiceBranchId={invoice.BranchId}; correlationId={_correlationIdProvider.GetCorrelationId()}; amount={allocAmount}",
                        cancellationToken);
                }

                payment.UnallocatedAmount -= allocAmount;

                var newStatus = allocAmount >= openBalance
                    ? CustomerInvoiceStatus.Paid
                    : CustomerInvoiceStatus.PartiallyPaid;
                var oldStatus = invoice.Status;
                invoice.Status = newStatus;
                invoice.UpdatedAt = DateTimeOffset.UtcNow;
                if (oldStatus != newStatus)
                {
                    await _audit.WriteAsync(
                        "User", _currentUser.UserId?.ToString(), "CustomerInvoiceStatusTransition",
                        "CustomerInvoice", invoiceId.ToString(), invoice.BranchId.ToString(),
                        $"{oldStatus} → {newStatus}; reason: Payment allocation", cancellationToken);
                }
            }

            // FIN-030 exposure conversion (complements INC3): allocated amounts
            // leave OutstandingInvoices in the same TXN.
            var exposure = await _db.CustomerCreditExposures
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(x => x.CustomerId == payment.CustomerId, cancellationToken);
            if (exposure is not null)
            {
                exposure.OutstandingInvoices -= totalAllocated;
                exposure.UpdatedAt = DateTimeOffset.UtcNow;
            }

            payment.UpdatedAt = DateTimeOffset.UtcNow;

            await _audit.WriteAsync(
                "User", _currentUser.UserId?.ToString(), "CustomerPaymentAllocated",
                "CustomerPayment", paymentId.ToString(), payment.RecordingBranchId.ToString(),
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

    private async Task AcquireInvoiceLocksAsync(
        IEnumerable<Guid> invoiceIds,
        CancellationToken cancellationToken)
    {
        if (!_db.Database.IsRelational())
            return;

        foreach (var id in invoiceIds.OrderBy(x => x))
        {
            await _db.Database.ExecuteSqlRawAsync(
                "SELECT Id FROM [finance].[CustomerInvoice] WITH (UPDLOCK, ROWLOCK) WHERE Id = {0}",
                id);
        }
    }

    private async Task<decimal> ComputeOpenBalanceAsync(
        CustomerInvoice invoice,
        CancellationToken cancellationToken)
    {
        // FIN-CALC-14: total − allocations − applied credit notes (FIN-025 INC2
        // activates the credit term reserved at 0 since FIN-020 INC4, D9).
        var totalAllocated = await _db.CustomerPaymentAllocations
            .Where(a => a.CustomerInvoiceId == invoice.Id)
            .SumAsync(a => (decimal?)a.Amount, cancellationToken) ?? 0m;

        var totalCredited = await _db.CustomerCreditNotes
            .Where(n => n.CustomerInvoiceId == invoice.Id
                     && n.Status == CustomerCreditNoteStatus.Applied)
            .SumAsync(n => (decimal?)n.Amount, cancellationToken) ?? 0m;

        return invoice.TotalAmount - totalAllocated - totalCredited;
    }

    private async Task<IReadOnlyList<CustomerPaymentAllocation>> ReplayAllocationsAsync(
        Guid paymentId,
        string? snapshotJson,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(snapshotJson))
        {
            try
            {
                var items = System.Text.Json.JsonSerializer
                    .Deserialize<List<CustomerAllocationSnapshot>>(snapshotJson);
                if (items is not null)
                {
                    return items
                        .Select(i => new CustomerPaymentAllocation
                        {
                            Id = i.Id,
                            PaymentId = i.PaymentId,
                            CustomerInvoiceId = i.CustomerInvoiceId,
                            RecordingBranchId = i.RecordingBranchId,
                            InvoiceBranchId = i.InvoiceBranchId,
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

        return await _db.CustomerPaymentAllocations
            .Where(a => a.PaymentId == paymentId)
            .ToListAsync(cancellationToken);
    }

    private static string SerializeAllocations(IEnumerable<CustomerPaymentAllocation> allocations) =>
        System.Text.Json.JsonSerializer.Serialize(
            allocations
                .Select(a => new CustomerAllocationSnapshot(a.Id, a.PaymentId, a.CustomerInvoiceId, a.RecordingBranchId, a.InvoiceBranchId, a.Amount, a.AllocatedAt))
                .ToList());

    private sealed record CustomerAllocationSnapshot(
        Guid Id,
        Guid PaymentId,
        Guid CustomerInvoiceId,
        Guid RecordingBranchId,
        Guid InvoiceBranchId,
        decimal Amount,
        DateTimeOffset AllocatedAt);

    private static string BuildAllocationIdempotencyKey(Guid? userId, Guid paymentId, string idempotencyKey) =>
        $"customer-payment-allocation:{(userId?.ToString() ?? "anon")}:{paymentId}:{idempotencyKey}";

    /// <summary>
    /// FIN-030 (AR reversal; PRD FIN-014 is AP-side — same never-delete/reversal
    /// rule mirrored): reverse a customer payment. Payments are never deleted; a reversal
    /// entry with reason is created and the payment moves to Reversed. Reversing an
    /// already-reversed payment is an idempotent no-op.
    /// </summary>
    public async Task<CustomerPayment> ReversePaymentAsync(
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
            var payment = await _db.CustomerPayments
                .FirstOrDefaultAsync(p => p.Id == paymentId, cancellationToken);

            if (payment == null)
                throw new InvalidOperationException($"Customer payment {paymentId} not found.");

            _branchGuard.RequireAccess(payment.RecordingBranchId);

            if (payment.Status == CustomerPaymentStatus.Reversed)
                return payment; // Idempotent: already reversed.

            if (!await _permissionResolver.HasPermissionAsync(
                    _currentUser.UserId ?? Guid.Empty,
                    PermissionCodes.FinancePaymentRecord,
                    cancellationToken))
            {
                throw new InvalidOperationException($"Missing permission {PermissionCodes.FinancePaymentRecord}.");
            }

            var reversal = new CustomerPaymentReversal
            {
                Id = Guid.NewGuid(),
                OriginalPaymentId = paymentId,
                ReversalReason = reversalReason,
                ReversedAt = DateTimeOffset.UtcNow,
                ReversedBy = reversedBy,
            };
            _db.CustomerPaymentReversals.Add(reversal);

            payment.Status = CustomerPaymentStatus.Reversed;
            payment.ReversedAt = DateTimeOffset.UtcNow;
            payment.ReversedBy = reversedBy;
            payment.ReversalReason = reversalReason;
            payment.UnallocatedAmount = 0;
            payment.UpdatedAt = DateTimeOffset.UtcNow;

            await _audit.WriteAsync(
                "User", _currentUser.UserId?.ToString(), "CustomerPaymentReversed",
                "CustomerPayment", paymentId.ToString(), payment.RecordingBranchId.ToString(),
                $"reason: {reversalReason}; reversed by {reversedBy}; correlationId={_correlationIdProvider.GetCorrelationId()}",
                cancellationToken);

            await _db.SaveChangesAsync(cancellationToken);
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
    /// IDEM-02: scope the key by operation + user/client + logical resource (customer).
    /// Stored in the IdempotencyKey column so it is unique per user + customer + key.
    /// </summary>
    private static string BuildRecordIdempotencyKey(Guid? userId, Guid customerId, string idempotencyKey) =>
        $"customer-payment:{(userId?.ToString() ?? "anon")}:{customerId}:{idempotencyKey}";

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