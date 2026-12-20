using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;

namespace SupplyForge.Finance.Infrastructure.Services;

/// <summary>
/// INB-042 (P1A): processes a <c>SupplierReturnPosted</c> notification from
/// Inbound and records that Finance expects a supplier credit/debit note.
/// <para>
/// This is the consumption side of INB-042. The PRD requires Finance to be
/// <i>notified to expect</i> a credit/debit note; it does <b>not</b> authorise
/// auto-creating a <see cref="CreditNote"/> (no amount / note number / invoice
/// linkage is present in the event). The actual note remains a manual FIN-007
/// action — see the owner brief in <c>docs/OWNER-DECISIONS-REVIEW.md</c>.
/// </para>
/// <para>
/// Idempotent (IDEM-03): exactly one <see cref="SupplierReturnExpectation"/> per
/// <c>SupplierReturnId</c> (unique index + idempotency store). Duplicate
/// delivery is a no-op. Branch-safe (BRN-010): the caller (outbox consumer)
/// runs in a system scope; the branch guard re-checks access. Transactional
/// (MOD-TXN-01): the expectation row, audit and idempotency complete commit in
/// one ambient session.
/// </para>
/// </summary>
public sealed class SupplierReturnExpectationService
{
    private readonly FinanceDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly ICorrelationIdProvider _correlationIdProvider;
    private readonly IIdempotencyStore _idempotency;
    private readonly IDbSessionFactory _sessionFactory;
    private readonly IBranchGuard _branchGuard;
    private readonly IAuditWriter _audit;

    public SupplierReturnExpectationService(
        FinanceDbContext db,
        ICurrentUser currentUser,
        ICorrelationIdProvider correlationIdProvider,
        IIdempotencyStore idempotency,
        IDbSessionFactory sessionFactory,
        IBranchGuard branchGuard,
        IAuditWriter audit)
    {
        _db = db;
        _currentUser = currentUser;
        _correlationIdProvider = correlationIdProvider;
        _idempotency = idempotency;
        _sessionFactory = sessionFactory;
        _branchGuard = branchGuard;
        _audit = audit;
    }

    /// <summary>
    /// Records Finance's expectation of a supplier credit/debit note for a
    /// shipped supplier return. Idempotent by <paramref name="supplierReturnId"/>.
    /// Returns <c>true</c> when a new expectation was created, <c>false</c> on a
    /// duplicate (already-expected) delivery.
    /// </summary>
    public async Task<bool> ExpectNoteAsync(
        Guid supplierReturnId,
        Guid supplierId,
        Guid branchId,
        Guid warehouseId,
        DateTimeOffset shippedAt,
        string? correlationId,
        CancellationToken ct = default)
    {
        _branchGuard.RequireAccess(branchId);

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey(supplierReturnId);
        string hash = ComputeHash(supplierReturnId, supplierId, branchId, warehouseId, shippedAt);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                {
                    var existing = await _db.SupplierReturnExpectations
                        .IgnoreQueryFilters()
                        .FirstOrDefaultAsync(x => x.SupplierReturnId == supplierReturnId, ct);
                    if (existing is null)
                    {
                        throw new InvalidOperationException(
                            "Idempotency replay found no SupplierReturnExpectation for the completed key (IDEM-03).");
                    }
                    await session.CommitAsync(ct);
                    return false;
                }
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException(
                    "Idempotency payload mismatch on supplier return expectation (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException(
                    "A concurrent request is already processing this supplier return expectation (IDEM-05).");
        }

        // INB-042: exactly one expectation per supplier return. A row created
        // outside the idempotency path (e.g. a prior crash after commit) is
        // treated as a duplicate — never a second expectation.
        var already = await _db.SupplierReturnExpectations
            .IgnoreQueryFilters()
            .AnyAsync(x => x.SupplierReturnId == supplierReturnId, ct);
        if (already)
        {
            await _idempotency.CompleteAsync(key, null, ct);
            await session.CommitAsync(ct);
            return false;
        }

        var expectation = new SupplierReturnExpectation
        {
            Id = Guid.NewGuid(),
            SupplierReturnId = supplierReturnId,
            SupplierId = supplierId,
            BranchId = branchId,
            WarehouseId = warehouseId,
            ShippedAt = shippedAt,
            CorrelationId = correlationId,
            Status = SupplierReturnExpectationStatus.Expected,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        };

        _db.SupplierReturnExpectations.Add(expectation);

        await _audit.WriteAsync(
            actorType: "System",
            actorId: _currentUser.UserId?.ToString(),
            action: "SupplierReturnExpected",
            entityType: "SupplierReturnExpectation",
            entityId: expectation.Id.ToString(),
            branchId: branchId.ToString(),
            detailsJson: $"supplierReturnId: {supplierReturnId}; supplierId: {supplierId}",
            ct);

        await _db.SaveChangesAsync(ct);
        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
        return true;
    }

    private static string BuildKey(Guid supplierReturnId) =>
        $"supplierreturn-expectation:{supplierReturnId}";

    private static string ComputeHash(
        Guid supplierReturnId, Guid supplierId, Guid branchId, Guid warehouseId, DateTimeOffset shippedAt)
    {
        string input = string.Join('|', supplierReturnId, supplierId, branchId, warehouseId, shippedAt);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(input)));
    }
}