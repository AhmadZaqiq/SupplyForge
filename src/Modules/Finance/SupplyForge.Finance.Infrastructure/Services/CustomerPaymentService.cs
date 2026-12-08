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
/// exist to allocate against. Payments are never deleted (FIN-014) — reversal creates a
/// reversal entry. Idempotent (IDEM-01..07), audited, branch-safe (BRN-010), and
/// transactional (MOD-TXN-01). Finance owns this table — no cross-module table access.
/// <para>
/// Allocation to customer invoices is intentionally NOT implemented here: it requires the
/// CustomerInvoice entity (FIN-020), which is a separate, still-deferred requirement. See
/// <c>docs/OWNER-DECISIONS-REVIEW.md</c> for the dependency brief.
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
    /// FIN-014 (AR): reverse a customer payment. Payments are never deleted; a reversal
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