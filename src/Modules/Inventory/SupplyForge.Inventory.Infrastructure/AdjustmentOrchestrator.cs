using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SupplyForge.Inventory.Domain;
using SupplyForge.Inventory.Infrastructure;
using SupplyForge.Inventory.Infrastructure.Data;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Outbox;

namespace SupplyForge.Inventory.Infrastructure;

/// <summary>
/// Orchestrates the Adjustment document lifecycle (INV-040, INV-032, INV-041, INV-042).
/// Two kinds of adjustment:
/// 1. Normal adjustment (no SourceDocumentType): posts AdjustmentIn/AdjustmentOut movements via poster.
/// 2. Transfer-shortfall reconciliation (SourceDocumentType = "Transfer", SourceDocumentId = TransferId):
///    audit-only, Status = Posted, creates no StockMovements.
/// Normal adjustment lifecycle: Draft → [PendingApproval] → Approved → Posted → Rejected.
/// INV-041: Threshold approval gate with creator tracking; creator cannot approve (PLT-032).
/// All commands run inside ambient transactions (ADR-003, MOD-TXN-01).
/// </summary>
public sealed class AdjustmentOrchestrator
{
    private readonly InventoryDbContext _inventory;
    private readonly StockMovementPoster _poster;
    private readonly IBranchGuard _branchGuard;
    private readonly IDbSessionFactory _sessionFactory;
    private readonly IPermissionResolver _permissionResolver;
    private readonly ICurrentUser _currentUser;
    private readonly ICorrelationIdProvider _correlationIdProvider;
    private readonly IIdempotencyStore _idempotency;
    private readonly IOutbox _outbox;
    private readonly IAuditWriter _audit;
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly ICurrentBranchScope? _currentBranchScope;

    /// <summary>
    /// Hardcoded approval threshold for Adjustment documents (Option B, INV-041).
    /// Adjustments above this value require approval; below are auto-approved.
    /// </summary>
    private const decimal AdjustmentApprovalThresholdValue = 1000m;

    public AdjustmentOrchestrator(
        InventoryDbContext inventory,
        StockMovementPoster poster,
        IBranchGuard branchGuard,
        IDbSessionFactory sessionFactory,
        IPermissionResolver permissionResolver,
        ICurrentUser currentUser,
        ICorrelationIdProvider correlationIdProvider,
        IIdempotencyStore idempotency,
        IOutbox outbox,
        IAuditWriter audit,
        IServiceScopeFactory? scopeFactory = null,
        ICurrentBranchScope? currentBranchScope = null)
    {
        _inventory = inventory;
        _poster = poster;
        _branchGuard = branchGuard;
        _sessionFactory = sessionFactory;
        _permissionResolver = permissionResolver;
        _currentUser = currentUser;
        _correlationIdProvider = correlationIdProvider;
        _idempotency = idempotency;
        _outbox = outbox;
        _audit = audit;
        _scopeFactory = scopeFactory;
        _currentBranchScope = currentBranchScope;
    }

    /// <summary>
    /// Creates a normal adjustment in Draft status with the given lines.
    /// Branch access is validated for the adjustment's BranchId.
    /// Records the creator (INV-041). Idempotent by <paramref name="idempotencyKey"/>.
    /// </summary>
    public async Task<Guid> CreateAdjustmentAsync(
        string reasonCode,
        string comment,
        Guid branchId,
        IReadOnlyList<AdjustmentLineInput> lines,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reasonCode))
        {
            throw new ArgumentException("Reason code is required.", nameof(reasonCode));
        }
        if (lines is null || lines.Count == 0)
        {
            throw new ArgumentException("At least one adjustment line is required.", nameof(lines));
        }
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new ArgumentException("Idempotency key is required.", nameof(idempotencyKey));
        }

        _branchGuard.RequireAccess(branchId);

        // Validate adjustment line quantity/movement-type consistency
        // before persisting any document or line (INV-040 application boundary).
        int lineIndex = 0;
        foreach (AdjustmentLineInput line in lines)
        {
            if (line.Qty == 0m)
            {
                throw new InvalidOperationException(
                    $"Adjustment line {lineIndex} has zero quantity; zero movements are not permitted (INV-040).");
            }
            if (line.MovementType == StockMovement.MovementTypes.AdjustmentIn && line.Qty < 0m)
            {
                throw new InvalidOperationException(
                    $"Adjustment line {lineIndex} is AdjustmentIn with negative quantity {line.Qty}; AdjustmentIn requires positive quantity (INV-040).");
            }
            if (line.MovementType == StockMovement.MovementTypes.AdjustmentOut && line.Qty > 0m)
            {
                throw new InvalidOperationException(
                    $"Adjustment line {lineIndex} is AdjustmentOut with positive quantity {line.Qty}; AdjustmentOut requires negative quantity (INV-040).");
            }
            lineIndex++;
        }

        var creatorId = _currentUser.UserId ?? Guid.Empty;

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("create", idempotencyKey);
        string hash = ComputeCreateHash(reasonCode, comment, branchId, lines, creatorId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                // Replay: find existing adjustment by deterministic id
                Guid existingId = DeriveAdjustmentId(key);
                bool exists = await _inventory.Adjustments.AnyAsync(a => a.AdjustmentId == existingId, ct);
                if (!exists)
                {
                    throw new InvalidOperationException("Idempotency replay found no adjustment for the completed key (IDEM-03).");
                }
                await session.CommitAsync(ct);
                return existingId;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on adjustment create (IDEM-04).");

            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        var adjustment = new Adjustment
        {
            AdjustmentId = DeriveAdjustmentId(key),
            ReasonCode = reasonCode,
            Comment = comment,
            Status = Adjustment.Statuses.Draft,
            SourceDocumentType = null,
            SourceDocumentId = null,
            BranchId = branchId,
            CreatedByUserId = creatorId,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        _inventory.Adjustments.Add(adjustment);

        int index = 0;
        foreach (AdjustmentLineInput line in lines)
        {
            var adjustmentLine = new AdjustmentLine
            {
                AdjustmentLineId = Guid.NewGuid(),
                AdjustmentId = adjustment.AdjustmentId,
                ProductId = line.ProductId,
                WarehouseId = line.WarehouseId,
                LocationId = line.LocationId,
                Qty = line.Qty,
                MovementType = line.MovementType,
                CreatedAt = DateTimeOffset.UtcNow,
            };
            _inventory.AdjustmentLines.Add(adjustmentLine);
            index++;
        }

        await _inventory.SaveChangesAsync(ct);

        await _audit.WriteAsync(
            actorType: "User",
            actorId: creatorId.ToString(),
            action: "AdjustmentCreated",
            entityType: "Adjustment",
            entityId: adjustment.AdjustmentId.ToString(),
            branchId: branchId.ToString(),
            detailsJson: null,
            ct);

        await _idempotency.CompleteAsync(key, null, ct);

        await session.CommitAsync(ct);

        return adjustment.AdjustmentId;
    }

    /// <summary>
    /// Creates a transfer-shortfall reconciliation adjustment (INV-032).
    /// Audit-only: Status = Posted, creates no StockMovements.
    /// Unlike normal adjustments (INV-040), transfer-shortfall adjustments bypass the
    /// Draft → Approved → Posted lifecycle because they create no StockMovements and
    /// serve purely as documentation of a transfer shortfall. Status is Posted directly
    /// since no movement posting requires the Approved → Posted transition.
    /// Duplicate prevention: rejects if a Transfer adjustment already exists for this TransferId.
    /// </summary>
    public async Task<Guid> CreateTransferShortfallAdjustmentAsync(
        Guid transferId,
        string reasonCode,
        string comment,
        Guid branchId,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reasonCode))
        {
            throw new ArgumentException("Reason code is required.", nameof(reasonCode));
        }
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new ArgumentException("Idempotency key is required.", nameof(idempotencyKey));
        }

        var creatorId = _currentUser.UserId ?? Guid.Empty;

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        // Lock the Transfer row to serialize concurrent shortfall adjustment creation
        Transfer? transfer = await _inventory.Transfers
            .FromSqlInterpolated($"SELECT * FROM inventory.Transfer WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE TransferId = {transferId}")
            .AsTracking()
            .FirstOrDefaultAsync(ct);

        if (transfer is null)
        {
            throw new InvalidOperationException("Transfer not found.");
        }

        if (transfer.Status != Transfer.Statuses.InTransit && transfer.Status != Transfer.Statuses.Received)
        {
            throw new InvalidOperationException("Only In Transit or Received transfers can be reconciled with a shortfall adjustment.");
        }

        if (transfer.ReceivedQty >= transfer.ShippedQty)
        {
            throw new InvalidOperationException("No shortfall exists for this transfer.");
        }

        // Branch ownership: the adjustment's branch must own the transfer
        _branchGuard.RequireAccess(branchId);
        if (branchId != transfer.BranchId)
        {
            throw new InvalidOperationException(
                "Branch scope rejected: adjustment branch does not own the transfer (BRN-012).");
        }

        string key = BuildKey("create-shortfall", idempotencyKey);
        string hash = ComputeShortfallCreateHash(transferId, reasonCode, comment, branchId, creatorId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                Guid existingId = DeriveAdjustmentId(key);
                bool exists = await _inventory.Adjustments.AnyAsync(a => a.AdjustmentId == existingId, ct);
                if (!exists)
                {
                    throw new InvalidOperationException("Idempotency replay found no shortfall adjustment for the completed key (IDEM-03).");
                }
                await session.CommitAsync(ct);
                return existingId;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on shortfall adjustment create (IDEM-04).");

            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        // Duplicate prevention within the same ambient transaction
        bool duplicate = await _inventory.Adjustments
            .AnyAsync(a => a.SourceDocumentType == "Transfer" && a.SourceDocumentId == transferId, ct);
        if (duplicate)
        {
            throw new InvalidOperationException(
                "A transfer-shortfall adjustment already exists for this transfer (INV-032 duplicate prevention).");
        }

        var adjustment = new Adjustment
        {
            AdjustmentId = DeriveAdjustmentId(key),
            ReasonCode = reasonCode,
            Comment = comment,
            Status = Adjustment.Statuses.Posted,
            SourceDocumentType = "Transfer",
            SourceDocumentId = transferId,
            BranchId = branchId,
            CreatedByUserId = creatorId,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        _inventory.Adjustments.Add(adjustment);
        await _inventory.SaveChangesAsync(ct);

        await _audit.WriteAsync(
            actorType: "User",
            actorId: creatorId.ToString(),
            action: "TransferShortfallAdjustmentCreated",
            entityType: "Adjustment",
            entityId: adjustment.AdjustmentId.ToString(),
            branchId: branchId.ToString(),
            detailsJson: JsonSerializer.Serialize(new { transferId }),
            ct);

        await _idempotency.CompleteAsync(key, null, ct);

        await session.CommitAsync(ct);

        return adjustment.AdjustmentId;
    }

    /// <summary>
    /// Submits a Draft adjustment for approval (Draft → PendingApproval).
    /// Evaluates threshold (INV-041): if amount exceeds hardcoded threshold, transitions to PendingApproval.
    /// If below threshold, transitions directly to Approved. Records the creator (CreatedByUserId).
    /// Idempotent by <paramref name="idempotencyKey"/>.
    /// </summary>
    public async Task SubmitForApprovalAsync(Guid adjustmentId, string idempotencyKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new ArgumentException("Idempotency key is required.", nameof(idempotencyKey));
        }

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("submit-for-approval", idempotencyKey);
        string hash = ComputeSubmitHash(adjustmentId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on adjustment submit-for-approval (IDEM-04).");

            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        // Load by id ignoring the read filter so a foreign-branch adjustment is
        // found and then rejected by RequireAccess (BRN-011/012 → 404).
        Adjustment? adjustment = await _inventory.Adjustments
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(a => a.AdjustmentId == adjustmentId, ct);
        if (adjustment is null)
        {
            throw new InvalidOperationException("Adjustment not found.");
        }

        _branchGuard.RequireAccess(adjustment.BranchId);

        if (adjustment.Status != Adjustment.Statuses.Draft)
        {
            throw new InvalidOperationException("Only Draft adjustments can be submitted for approval.");
        }

        // Load adjustment lines for threshold evaluation
        List<AdjustmentLine> lines = await _inventory.AdjustmentLines
            .Where(l => l.AdjustmentId == adjustmentId)
            .OrderBy(l => l.CreatedAt)
            .ToListAsync(ct);

        // Compute adjustment value for threshold evaluation (INV-041)
        // Value = sum of |qty| × WAC per line. Fail-closed: any missing cost → approval required.
        decimal adjustmentValue = 0m;
        bool anyCostMissing = false;
        foreach (AdjustmentLine line in lines)
        {
            ProductCost? cost = await _inventory.ProductCosts
                .FirstOrDefaultAsync(pc => pc.ProductId == line.ProductId && pc.WarehouseId == line.WarehouseId, ct);
            if (cost is not null)
            {
                adjustmentValue += Math.Abs(line.Qty) * cost.AvgCost;
            }
            else
            {
                anyCostMissing = true;
            }
        }

        var currentUserId = _currentUser.UserId ?? Guid.Empty;

        // INV-041: above threshold → approval; below threshold → auto-approve.
        if (anyCostMissing || adjustmentValue > AdjustmentApprovalThresholdValue)
        {
            adjustment.Status = Adjustment.Statuses.PendingApproval;
            adjustment.UpdatedAt = DateTimeOffset.UtcNow;

            await _audit.WriteAsync(
                actorType: "User",
                actorId: currentUserId.ToString(),
                action: "AdjustmentSubmittedForApproval",
                entityType: "Adjustment",
                entityId: adjustment.AdjustmentId.ToString(),
                branchId: adjustment.BranchId.ToString(),
                detailsJson: JsonSerializer.Serialize(new
                {
                    adjustmentValue,
                    threshold = AdjustmentApprovalThresholdValue,
                    requiresApproval = true,
                }),
                ct);
        }
        else
        {
            // Below threshold: auto-approve
            adjustment.Status = Adjustment.Statuses.Approved;
            adjustment.ApprovedByUserId = currentUserId;
            adjustment.UpdatedAt = DateTimeOffset.UtcNow;

            await _audit.WriteAsync(
                actorType: "User",
                actorId: currentUserId.ToString(),
                action: "AdjustmentAutoApproved",
                entityType: "Adjustment",
                entityId: adjustment.AdjustmentId.ToString(),
                branchId: adjustment.BranchId.ToString(),
                detailsJson: JsonSerializer.Serialize(new { adjustmentValue, reason = "Below approval threshold" }),
                ct);
        }

        await _inventory.SaveChangesAsync(ct);

        await _idempotency.CompleteAsync(key, null, ct);

        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Approves a Draft or PendingApproval adjustment using direct Option B gating.
    /// Requires permission perm:approval.approve, branch access, and no self-approval (PLT-032).
    /// For Draft (below threshold): direct approval with audit.
    /// Idempotent by <paramref name="idempotencyKey"/>.
    /// </summary>
    public async Task ApproveAdjustmentAsync(Guid adjustmentId, string idempotencyKey, string comment, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new ArgumentException("Idempotency key is required.", nameof(idempotencyKey));
        }
        if (string.IsNullOrWhiteSpace(comment))
        {
            throw new ArgumentException("Comment is required for approval.", nameof(comment));
        }

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("approve", idempotencyKey);
        string hash = ComputeApproveHash(adjustmentId, comment);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on adjustment approve (IDEM-04).");

            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        Adjustment? adjustment = await _inventory.Adjustments
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(a => a.AdjustmentId == adjustmentId, ct);
        if (adjustment is null)
        {
            throw new InvalidOperationException("Adjustment not found.");
        }

        var currentUserId = _currentUser.UserId ?? Guid.Empty;

        _branchGuard.RequireAccess(adjustment.BranchId);

        // Permission: perm:approval.approve (Option B single permission)
        bool hasPermission = await _permissionResolver.HasPermissionAsync(currentUserId, PermissionCodes.ApprovalApprove, ct);
        if (!hasPermission)
        {
            throw new UnauthorizedAccessException($"Missing required permission: {PermissionCodes.ApprovalApprove} (PLT-034).");
        }

        if (adjustment.Status == Adjustment.Statuses.PendingApproval)
        {
            // PLT-032: No self-approval — creator cannot approve their own document.
            if (adjustment.CreatedByUserId == currentUserId)
            {
                throw new UnauthorizedAccessException("Creator cannot approve their own adjustment (PLT-032).");
            }

            adjustment.Status = Adjustment.Statuses.Approved;
            adjustment.ApprovedByUserId = currentUserId;
            adjustment.UpdatedAt = DateTimeOffset.UtcNow;

            await _audit.WriteAsync(
                actorType: "User",
                actorId: currentUserId.ToString(),
                action: "AdjustmentApproved",
                entityType: "Adjustment",
                entityId: adjustment.AdjustmentId.ToString(),
                branchId: adjustment.BranchId.ToString(),
                detailsJson: JsonSerializer.Serialize(new
                {
                    decision = "Approve",
                    comment,
                }),
                ct);
        }
        else if (adjustment.Status == Adjustment.Statuses.Draft)
        {
            // Direct approval (below threshold case)
            // PLT-032: No self-approval.
            if (adjustment.CreatedByUserId == currentUserId)
            {
                throw new UnauthorizedAccessException("Creator cannot approve their own adjustment (PLT-032).");
            }

            adjustment.Status = Adjustment.Statuses.Approved;
            adjustment.ApprovedByUserId = currentUserId;
            adjustment.UpdatedAt = DateTimeOffset.UtcNow;

            await _audit.WriteAsync(
                actorType: "User",
                actorId: currentUserId.ToString(),
                action: "AdjustmentDirectApproved",
                entityType: "Adjustment",
                entityId: adjustment.AdjustmentId.ToString(),
                branchId: adjustment.BranchId.ToString(),
                detailsJson: JsonSerializer.Serialize(new { comment }),
                ct);
        }
        else
        {
            throw new InvalidOperationException("Only Draft or Pending Approval adjustments can be approved.");
        }

        await _inventory.SaveChangesAsync(ct);

        await _idempotency.CompleteAsync(key, null, ct);

        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Posts an Approved adjustment (Approved → Posted).
    /// Normal adjustments post AdjustmentIn/AdjustmentOut movements via the poster
    /// (negative stock guard enforced). Transfer-shortfall adjustments are already Posted.
    /// Idempotent per line.
    /// </summary>
    public Task PostAdjustmentAsync(Guid adjustmentId, CancellationToken ct = default)
    {
        // D-14 §6 / brief §15 defect #2 remediation: a 1205 victim's ambient TXN
        // is already rolled back, so retry replays the WHOLE post in a fresh
        // scope (fresh DbContexts) with the same per-line idempotency keys —
        // the poster's claims were rolled back with the TXN and are re-claimed.
        if (_scopeFactory is null)
        {
            return PostAdjustmentOnceAsync(adjustmentId, ct);
        }

        // Attempt 0 runs in the ambient scope (happy-path semantics unchanged);
        // only a genuine 1205 replay runs fresh-scope, where the victim
        // context's tracked entities must not be reused (D-14 §6).
        return DeadlockRetry.RunAsync(async (attempt, token) =>
        {
            if (attempt == 0)
            {
                await PostAdjustmentOnceAsync(adjustmentId, token);
                return;
            }

            using var scope = _scopeFactory.CreateScope();
            BranchScopePropagation.Apply(scope.ServiceProvider, _currentBranchScope);
            var self = scope.ServiceProvider.GetRequiredService<AdjustmentOrchestrator>();
            await self.PostAdjustmentOnceAsync(adjustmentId, token);
        }, ReservationService.IsDeadlock, DeadlockRetry.DefaultMaxRetries, ct);
    }

    private async Task PostAdjustmentOnceAsync(Guid adjustmentId, CancellationToken ct = default)
    {
        Adjustment? adjustment = await _inventory.Adjustments
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(a => a.AdjustmentId == adjustmentId, ct);
        if (adjustment is null)
        {
            throw new InvalidOperationException("Adjustment not found.");
        }
        _branchGuard.RequireAccess(adjustment.BranchId);

        // Transfer-shortfall adjustments are audit-only and already Posted
        if (adjustment.SourceDocumentType == "Transfer")
        {
            if (adjustment.Status != Adjustment.Statuses.Posted)
            {
                throw new InvalidOperationException("Transfer-shortfall adjustment must be in Posted status.");
            }
            return;
        }

        if (adjustment.Status != Adjustment.Statuses.Approved)
        {
            throw new InvalidOperationException("Only Approved adjustments can be posted.");
        }

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        List<AdjustmentLine> lines = await _inventory.AdjustmentLines
            .Where(l => l.AdjustmentId == adjustmentId)
            .OrderBy(l => l.CreatedAt)
            .ToListAsync(ct);

        int index = 0;
        foreach (AdjustmentLine line in lines)
        {
            StockMovement movement = new StockMovement
            {
                MovementId = Guid.NewGuid(),
                MovementType = line.MovementType,
                ProductId = line.ProductId,
                WarehouseId = line.WarehouseId,
                LocationId = line.LocationId,
                Qty = line.Qty,
                UnitCost = 0m,
                SourceDocumentType = "Adjustment",
                SourceDocumentId = adjustmentId,
                CreatedAt = DateTimeOffset.UtcNow,
            };

            string idemKey = $"adjustment:{adjustmentId}:line:{index}";
            string idemHash = ComputePayloadHash(movement);
            await _poster.PostAsync(movement, idemKey, idemHash, ct);

            index++;
        }

        adjustment.Status = Adjustment.Statuses.Posted;
        adjustment.UpdatedAt = DateTimeOffset.UtcNow;

        await _inventory.SaveChangesAsync(ct);

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "AdjustmentPosted",
            entityType: "Adjustment",
            entityId: adjustment.AdjustmentId.ToString(),
            branchId: adjustment.BranchId.ToString(),
            detailsJson: JsonSerializer.Serialize(new { lineCount = lines.Count }),
            ct);

        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Rejects an adjustment at any pre-posted state (Draft, PendingApproval, Approved → Rejected).
    /// Requires permission perm:approval.approve and branch access. No self-approval (PLT-032).
    /// Idempotent by <paramref name="idempotencyKey"/>.
    /// </summary>
    public async Task RejectAdjustmentAsync(Guid adjustmentId, string idempotencyKey, string comment, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new ArgumentException("Idempotency key is required.", nameof(idempotencyKey));
        }
        if (string.IsNullOrWhiteSpace(comment))
        {
            throw new ArgumentException("Comment is required for rejection.", nameof(comment));
        }

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("reject", idempotencyKey);
        string hash = ComputeRejectHash(adjustmentId, comment);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on adjustment reject (IDEM-04).");

            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        Adjustment? adjustment = await _inventory.Adjustments
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(a => a.AdjustmentId == adjustmentId, ct);
        if (adjustment is null)
        {
            throw new InvalidOperationException("Adjustment not found.");
        }

        var currentUserId = _currentUser.UserId ?? Guid.Empty;

        _branchGuard.RequireAccess(adjustment.BranchId);

        // Permission: perm:approval.approve (Option B single permission)
        bool hasPermission = await _permissionResolver.HasPermissionAsync(currentUserId, PermissionCodes.ApprovalApprove, ct);
        if (!hasPermission)
        {
            throw new UnauthorizedAccessException($"Missing required permission: {PermissionCodes.ApprovalApprove} (PLT-034).");
        }

        if (adjustment.Status == Adjustment.Statuses.Posted || adjustment.Status == Adjustment.Statuses.Rejected)
        {
            throw new InvalidOperationException("Posted or Rejected adjustments cannot be rejected again.");
        }

        if (adjustment.Status == Adjustment.Statuses.PendingApproval)
        {
            // PLT-032: No self-approval — creator cannot reject their own document.
            if (adjustment.CreatedByUserId == currentUserId)
            {
                throw new UnauthorizedAccessException("Creator cannot reject their own adjustment (PLT-032).");
            }

            adjustment.Status = Adjustment.Statuses.Rejected;
            adjustment.UpdatedAt = DateTimeOffset.UtcNow;

            await _audit.WriteAsync(
                actorType: "User",
                actorId: currentUserId.ToString(),
                action: "AdjustmentRejected",
                entityType: "Adjustment",
                entityId: adjustment.AdjustmentId.ToString(),
                branchId: adjustment.BranchId.ToString(),
                detailsJson: JsonSerializer.Serialize(new
                {
                    decision = "Reject",
                    comment,
                }),
                ct);
        }
        else
        {
            // Direct rejection (Draft or Approved without approval request)
            // PLT-032: No self-approval.
            if (adjustment.CreatedByUserId == currentUserId)
            {
                throw new UnauthorizedAccessException("Creator cannot reject their own adjustment (PLT-032).");
            }

            adjustment.Status = Adjustment.Statuses.Rejected;
            adjustment.UpdatedAt = DateTimeOffset.UtcNow;

            await _audit.WriteAsync(
                actorType: "User",
                actorId: currentUserId.ToString(),
                action: "AdjustmentDirectRejected",
                entityType: "Adjustment",
                entityId: adjustment.AdjustmentId.ToString(),
                branchId: adjustment.BranchId.ToString(),
                detailsJson: JsonSerializer.Serialize(new { comment }),
                ct);
        }

        await _inventory.SaveChangesAsync(ct);

        await _idempotency.CompleteAsync(key, null, ct);

        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Returns a PendingApproval adjustment for changes (PendingApproval → Draft).
    /// Requires permission perm:approval.approve and branch access. No self-approval (PLT-032).
    /// Idempotent by <paramref name="idempotencyKey"/>.
    /// </summary>
    public async Task ReturnForChangeAsync(Guid adjustmentId, string idempotencyKey, string comment, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new ArgumentException("Idempotency key is required.", nameof(idempotencyKey));
        }
        if (string.IsNullOrWhiteSpace(comment))
        {
            throw new ArgumentException("Comment is required for return-for-change.", nameof(comment));
        }

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("return-for-change", idempotencyKey);
        string hash = ComputeReturnHash(adjustmentId, comment);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on adjustment return-for-change (IDEM-04).");

            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        Adjustment? adjustment = await _inventory.Adjustments
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(a => a.AdjustmentId == adjustmentId, ct);
        if (adjustment is null)
        {
            throw new InvalidOperationException("Adjustment not found.");
        }

        var currentUserId = _currentUser.UserId ?? Guid.Empty;

        _branchGuard.RequireAccess(adjustment.BranchId);

        // Permission: perm:approval.approve (Option B single permission)
        bool hasPermission = await _permissionResolver.HasPermissionAsync(currentUserId, PermissionCodes.ApprovalApprove, ct);
        if (!hasPermission)
        {
            throw new UnauthorizedAccessException($"Missing required permission: {PermissionCodes.ApprovalApprove} (PLT-034).");
        }

        if (adjustment.Status != Adjustment.Statuses.PendingApproval)
        {
            throw new InvalidOperationException("Only PendingApproval adjustments can be returned for change.");
        }

        // PLT-032: No self-approval — creator cannot return their own document.
        if (adjustment.CreatedByUserId == currentUserId)
        {
            throw new UnauthorizedAccessException("Creator cannot return their own adjustment for change (PLT-032).");
        }

        // Transition back to Draft for modification
        adjustment.Status = Adjustment.Statuses.Draft;
        adjustment.UpdatedAt = DateTimeOffset.UtcNow;

        await _audit.WriteAsync(
            actorType: "User",
            actorId: currentUserId.ToString(),
            action: "AdjustmentReturnedForChange",
            entityType: "Adjustment",
            entityId: adjustment.AdjustmentId.ToString(),
            branchId: adjustment.BranchId.ToString(),
            detailsJson: JsonSerializer.Serialize(new
            {
                decision = "Return",
                comment,
            }),
            ct);

        await _inventory.SaveChangesAsync(ct);

        await _idempotency.CompleteAsync(key, null, ct);

        await session.CommitAsync(ct);
    }

    private static Guid DeriveAdjustmentId(string key)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return new Guid(hash.AsSpan(0, 16));
    }

    private string BuildKey(string commandType, string idempotencyKey)
    {
        string userId = _currentUser.UserId?.ToString() ?? "anonymous";
        return $"adjustment:{commandType}:{userId}:{idempotencyKey}";
    }

    private static string ComputeCreateHash(string reasonCode, string comment, Guid branchId, IReadOnlyList<AdjustmentLineInput> lines, Guid creatorId)
    {
        var sb = new StringBuilder();
        sb.Append(reasonCode).Append('|');
        sb.Append(comment).Append('|');
        sb.Append(branchId).Append('|');
        sb.Append(creatorId).Append('|');
        foreach (AdjustmentLineInput line in lines)
        {
            sb.Append(line.ProductId).Append(',')
              .Append(line.WarehouseId).Append(',')
              .Append(line.LocationId).Append(',')
              .Append(line.Qty).Append(',')
              .Append(line.MovementType).Append(';');
        }
        return Hash(sb.ToString());
    }

    private static string ComputeShortfallCreateHash(Guid transferId, string reasonCode, string comment, Guid branchId, Guid creatorId)
    {
        return Hash($"shortfall|{transferId}|{reasonCode}|{comment}|{branchId}|{creatorId}");
    }

    private static string ComputeSubmitHash(Guid adjustmentId)
    {
        return Hash($"submit|{adjustmentId}");
    }

    private static string ComputeApproveHash(Guid adjustmentId, string comment)
    {
        return Hash($"approve|{adjustmentId}|{comment}");
    }

    private static string ComputeRejectHash(Guid adjustmentId, string comment)
    {
        return Hash($"reject|{adjustmentId}|{comment}");
    }

    private static string ComputeReturnHash(Guid adjustmentId, string comment)
    {
        return Hash($"return|{adjustmentId}|{comment}");
    }

    private static string Hash(string input)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(input);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static string ComputePayloadHash(StockMovement movement)
    {
        string input = string.Format(
            "{0}|{1}|{2}|{3}|{4}|{5}|{6}|{7}",
            movement.MovementType,
            movement.ProductId,
            movement.WarehouseId,
            movement.LocationId,
            movement.Qty,
            movement.UnitCost,
            movement.SourceDocumentType,
            movement.SourceDocumentId);

        byte[] bytes = Encoding.UTF8.GetBytes(input);
        byte[] hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash);
    }
}

/// <summary>
/// Input for a single adjustment line (INV-040).
/// Qty positive for AdjustmentIn, negative for AdjustmentOut.
/// </summary>
public sealed record AdjustmentLineInput(
    Guid ProductId,
    Guid WarehouseId,
    Guid LocationId,
    decimal Qty,
    string MovementType);