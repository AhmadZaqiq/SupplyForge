using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Contracts.InvoiceGeneration;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Outbox;

namespace SupplyForge.Finance.Infrastructure.Services;

/// <summary>
/// Domain service for invoice generation (B1: FIN-027…039, FIN-029a).
/// Manages the InvoiceGeneration state machine per DispatchId:
/// NotStarted → Pending → Succeeded | Failed | Skipped.
/// On success: creates CustomerInvoice, releases proportional open-order
/// credit exposure via IReleaseCredit (MOD-15/MOD-17), publishes InvoiceIssued
/// outbox event.
/// </summary>
public sealed class InvoiceGenerationService
{
    private const string SequenceScope = "finance";
    private const string SequencePrefix = "INV";
    private const int SequencePadWidth = 8;

    private readonly FinanceDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IPermissionResolver _permissionResolver;
    private readonly ICorrelationIdProvider _correlationIdProvider;
    private readonly IIdempotencyStore _idempotency;
    private readonly IOutbox _outbox;
    private readonly IDbSessionFactory _sessionFactory;
    private readonly IBranchGuard _branchGuard;
    private readonly IAuditWriter _audit;

    /// <summary>
    /// IDEM-06 / IDEM-07: dispatch→invoice derived keys are retained for at least
    /// 7 days (longer than the 72-hour default) so a late retry cannot double-invoice.
    /// </summary>
    private static readonly TimeSpan DispatchToInvoiceRetention = TimeSpan.FromDays(7);

    public InvoiceGenerationService(
        FinanceDbContext db,
        ICurrentUser currentUser,
        IPermissionResolver permissionResolver,
        ICorrelationIdProvider correlationIdProvider,
        IIdempotencyStore idempotency,
        IOutbox outbox,
        IDbSessionFactory sessionFactory,
        IBranchGuard branchGuard,
        IAuditWriter audit)
    {
        _db = db;
        _currentUser = currentUser;
        _permissionResolver = permissionResolver;
        _correlationIdProvider = correlationIdProvider;
        _idempotency = idempotency;
        _outbox = outbox;
        _sessionFactory = sessionFactory;
        _branchGuard = branchGuard;
        _audit = audit;
    }

    /// <summary>
    /// Creates an InvoiceGeneration row (NotStarted) for a dispatch (FIN-027,
    /// FIN-028). Idempotent by dispatch id — same dispatch returns the existing
    /// row without creating a duplicate.
    /// Called by ShipmentDispatchedConsumer (event from Fulfillment, A4).
    /// </summary>
    public Task<Guid> CreateFromDispatchAsync(
        Guid dispatchId,
        Guid salesOrderId,
        Guid branchId,
        Guid customerId,
        CancellationToken ct = default) =>
        CreateFromDispatchAsync(dispatchId, salesOrderId, branchId, customerId, null, ct);

    /// <summary>
    /// FIN-020 (P1B): as above, plus the dispatch snapshot persisted on the
    /// generation row from the <c>ShipmentDispatched</c> payload (qty +
    /// frozen SO prices, FIN-021). A null snapshot is a pre-enrichment
    /// (legacy) event: the generation row is still created with no snapshot
    /// lines and the call does not fail (owner D4 condition); INC3 leaves
    /// such rows <c>AwaitingInvoice</c>. A non-null snapshot is validated
    /// before insert (FIN-020).
    /// </summary>
    public async Task<Guid> CreateFromDispatchAsync(
        Guid dispatchId,
        Guid salesOrderId,
        Guid branchId,
        Guid customerId,
        IReadOnlyList<DispatchLineSnapshot>? snapshotLines,
        CancellationToken ct = default)
    {
        _branchGuard.RequireAccess(branchId);
        ValidateSnapshotLines(snapshotLines);

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey(dispatchId.ToString());
        string hash = ComputeHash(dispatchId, salesOrderId, branchId, customerId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimWithRetentionAsync(
            key, hash, DispatchToInvoiceRetention, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                {
                    var existing = await _db.InvoiceGenerations
                        .IgnoreQueryFilters()
                        .FirstOrDefaultAsync(g => g.DispatchId == dispatchId, ct);
                    if (existing is null)
                    {
                        throw new InvalidOperationException(
                            "Idempotency replay found no InvoiceGeneration for the completed key (IDEM-03).");
                    }
                    await session.CommitAsync(ct);
                    return existing.Id;
                }
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on invoice generation create (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this dispatch (IDEM-05).");
        }

        var generation = new InvoiceGeneration
        {
            Id = DeriveGenerationId(key),
            DispatchId = dispatchId,
            SalesOrderId = salesOrderId,
            BranchId = branchId,
            CustomerId = customerId,
            Status = InvoiceGenerationStatus.NotStarted,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

        _db.InvoiceGenerations.Add(generation);

        // FIN-020: persist the dispatch snapshot in the same TXN. Replay
        // returned above never reaches here, so snapshot rows are never
        // duplicated or overwritten (FIN-020a).
        if (snapshotLines is not null)
        {
            foreach (DispatchLineSnapshot line in snapshotLines)
            {
                _db.InvoiceGenerationLines.Add(new InvoiceGenerationLine
                {
                    Id = Guid.NewGuid(),
                    InvoiceGenerationId = generation.Id,
                    SalesOrderLineId = line.SalesOrderLineId,
                    ProductId = line.ProductId,
                    Qty = line.Qty,
                    UnitPrice = line.UnitPrice,
                    Discount = line.Discount,
                    TaxRate = line.TaxRate,
                });
            }
        }

        await _db.SaveChangesAsync(ct);

        await _audit.WriteAsync(
            actorType: "System",
            actorId: _currentUser.UserId?.ToString(),
            action: "InvoiceGenerationCreated",
            entityType: "InvoiceGeneration",
            entityId: generation.Id.ToString(),
            branchId: branchId.ToString(),
            detailsJson: null,
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
        return generation.Id;
    }

    /// <summary>
    /// FIN-020: validates an enriched dispatch snapshot before insert
    /// (mirrors the Shipping consumer guards). Null (legacy event) passes;
    /// a present-but-empty, duplicated or non-positive snapshot fails closed.
    /// </summary>
    private static void ValidateSnapshotLines(IReadOnlyList<DispatchLineSnapshot>? snapshotLines)
    {
        if (snapshotLines is null)
        {
            return;
        }

        if (snapshotLines.Count == 0)
        {
            throw new InvalidOperationException(
                "Dispatch snapshot carries no lines (FIN-020).");
        }

        if (snapshotLines.Any(l => l.Qty <= 0m))
        {
            throw new InvalidOperationException(
                "Dispatch snapshot line quantity must be positive (FIN-020).");
        }

        if (snapshotLines.Select(l => l.SalesOrderLineId).Distinct().Count() != snapshotLines.Count)
        {
            throw new InvalidOperationException(
                "Dispatch snapshot carries duplicate Sales Order lines (FIN-020).");
        }
    }

    /// <summary>
    /// Processes an InvoiceGeneration row through the state machine
    /// (FIN-027): NotStarted → Pending → Succeeded | Failed.
    /// On Succeeded: creates CustomerInvoice, releases proportional credit
    /// via IReleaseCredit (MOD-15/MOD-17), publishes InvoiceIssued outbox event.
    /// </summary>
    public async Task ProcessGenerationAsync(Guid invoiceGenerationId, CancellationToken ct = default)
    {
        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey($"process:{invoiceGenerationId}");

        // IDEM-05: wait-and-replay (same pattern as
        // SupplierPaymentService.AllocatePaymentAsync). A concurrent same-key
        // caller waits for the winner and replays (AlreadyCompleted) instead
        // of being rejected with an InProgress exception; only a winner still
        // running after the wait window surfaces as InProgress (retryable).
        // IDEM-06/07: the retention-aware replay claim keeps the 7-day
        // DispatchToInvoiceRetention on this dispatch-derived key.
        IdempotencyClaimResult claim = await _idempotency.TryClaimOrReplayWithRetentionAsync(
            key, ComputeHash(invoiceGenerationId), DispatchToInvoiceRetention, cancellationToken: ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on invoice generation process (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is still processing this generation (IDEM-05); retry with the same key.");
        }

        var generation = await _db.InvoiceGenerations
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(g => g.Id == invoiceGenerationId, ct);
        if (generation is null)
        {
            throw new InvalidOperationException("InvoiceGeneration not found (FIN-027).");
        }

        _branchGuard.RequireAccess(generation.BranchId);

        if (generation.Status != InvoiceGenerationStatus.NotStarted)
        {
            throw new InvalidOperationException(
                $"InvoiceGeneration is already in {generation.Status} state; cannot reprocess (FIN-027).");
        }

        generation.Status = InvoiceGenerationStatus.Pending;
        generation.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);

        // Record attempt
        var attempt = new InvoiceGenerationAttempt
        {
            Id = Guid.NewGuid(),
            InvoiceGenerationId = generation.Id,
            AttemptNumber = 1,
            Status = "Processed",
            OccurredAt = DateTimeOffset.UtcNow,
        };
        _db.InvoiceGenerationAttempts.Add(attempt);
        await _db.SaveChangesAsync(ct);

        // TODO: Create CustomerInvoice + lines here when FIN-020 exists (blocked
        // on the D-14 → Fulfillment → Dispatch → Shipping chain). Until then no
        // CustomerInvoice can be linked, so the generation is processed but not
        // terminal: mark AwaitingInvoice, not Succeeded. The Succeeded
        // invariant lives on the entity (InvoiceGeneration.MarkSucceeded) and
        // throws if CustomerInvoiceId is null (FIN-027).
        generation.Status = InvoiceGenerationStatus.AwaitingInvoice;
        generation.UpdatedAt = DateTimeOffset.UtcNow;

        await _db.SaveChangesAsync(ct);

        await _audit.WriteAsync(
            actorType: "System",
            actorId: _currentUser.UserId?.ToString(),
            action: "InvoiceGenerationAwaitingInvoice",
            entityType: "InvoiceGeneration",
            entityId: generation.Id.ToString(),
            branchId: generation.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Manual retry of a Failed generation (FIN-038). Permission
    /// finance.invoice.generate (PLT-020). Idempotency key = dispatch id.
    /// </summary>
    public async Task RetryGenerationAsync(Guid dispatchId, CancellationToken ct = default)
    {
        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey($"retry:{dispatchId}");
        string hash = ComputeHash(dispatchId);

        // IDEM-05: wait-and-replay, as in ProcessGenerationAsync.
        // IDEM-06/07: retention-aware replay claim keeps the 7-day
        // DispatchToInvoiceRetention on this dispatch-derived key.
        IdempotencyClaimResult claim = await _idempotency.TryClaimOrReplayWithRetentionAsync(
            key, hash, DispatchToInvoiceRetention, cancellationToken: ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on invoice generation retry (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is still retrying this dispatch (IDEM-05); retry with the same key.");
        }

        var generation = await _db.InvoiceGenerations
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(g => g.DispatchId == dispatchId, ct);
        if (generation is null)
        {
            throw new InvalidOperationException("InvoiceGeneration not found for retry (FIN-038).");
        }

        _branchGuard.RequireAccess(generation.BranchId);

        if (!(await _permissionResolver.HasPermissionAsync(
                _currentUser.UserId ?? Guid.Empty, PermissionCodes.FinanceInvoiceGenerate, ct)))
        {
            throw new InvalidOperationException(
                $"User {_currentUser.UserId} lacks permission {PermissionCodes.FinanceInvoiceGenerate} (FIN-038).");
        }

        if (generation.Status != InvoiceGenerationStatus.Failed)
        {
            throw new InvalidOperationException(
                $"Only Failed generations can be retried; current status is {generation.Status} (FIN-038).");
        }

        // Reset to NotStarted so ProcessGenerationAsync can reprocess it
        generation.Status = InvoiceGenerationStatus.NotStarted;
        generation.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);

        await ProcessGenerationAsync(generation.Id, ct);
        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Marks a generation as Skipped (FIN-029a). Requires reason code + comment.
    /// Skipped is terminal by default in P1.
    /// </summary>
    public async Task SkipGenerationAsync(
        Guid dispatchId,
        string skipReason,
        string skipComment,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(skipReason))
        {
            throw new ArgumentException("Skip reason is required (FIN-029a).", nameof(skipReason));
        }
        if (string.IsNullOrWhiteSpace(skipComment))
        {
            throw new ArgumentException("Skip comment is required (FIN-029a).", nameof(skipComment));
        }

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey($"skip:{dispatchId}");

        IdempotencyClaimResult claim = await _idempotency.TryClaimWithRetentionAsync(
            key, ComputeHash(dispatchId, skipReason), DispatchToInvoiceRetention, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on invoice generation skip (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already skipping this dispatch (IDEM-05).");
        }

        var generation = await _db.InvoiceGenerations
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(g => g.DispatchId == dispatchId, ct);
        if (generation is null)
        {
            throw new InvalidOperationException("InvoiceGeneration not found for skip (FIN-029a).");
        }

        _branchGuard.RequireAccess(generation.BranchId);

        if (!(await _permissionResolver.HasPermissionAsync(
                _currentUser.UserId ?? Guid.Empty, PermissionCodes.FinanceInvoiceSkip, ct)))
        {
            throw new InvalidOperationException(
                $"User {_currentUser.UserId} lacks permission {PermissionCodes.FinanceInvoiceSkip} (FIN-029a).");
        }

        if (generation.Status == InvoiceGenerationStatus.Succeeded)
        {
            throw new InvalidOperationException(
                "Cannot skip a Succeeded invoice generation; it already has a linked CustomerInvoice (FIN-029a).");
        }

        generation.Status = InvoiceGenerationStatus.Skipped;
        generation.SkipReason = skipReason.Trim();
        generation.SkipComment = skipComment.Trim();
        generation.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "InvoiceGenerationSkipped",
            entityType: "InvoiceGeneration",
            entityId: generation.Id.ToString(),
            branchId: generation.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    private string BuildKey(string idempotencyKey)
    {
        string userId = _currentUser.UserId?.ToString() ?? "system";
        return $"invoice-generation:{userId}:{idempotencyKey}";
    }

    private static Guid DeriveGenerationId(string key)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        var hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(key));
        return new Guid(hash.AsSpan(0, 16));
    }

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
