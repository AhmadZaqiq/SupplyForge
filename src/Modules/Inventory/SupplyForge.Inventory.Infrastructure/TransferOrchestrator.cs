using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SupplyForge.Inventory.Domain;
using SupplyForge.Inventory.Infrastructure.Data;
using SupplyForge.Inventory.Infrastructure;
using SupplyForge.MasterData.Contracts.Warehouse;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Outbox;

namespace SupplyForge.Inventory.Infrastructure;

/// <summary>
/// Orchestrates the Transfer document lifecycle (INV-030, INV-031, INV-032, BRN-020–023, BRN-021).
/// Same-warehouse moves post both legs atomically; inter-warehouse splits shipping and receiving
/// into separate ambient transactions per leg/receipt.
/// Inter-branch transfers: Draft → PendingApproval → Approved → InTransit → Received → Closed.
/// Approval routing (BRN-021): both affected branches OR company-wide approver.
/// </summary>
public sealed class TransferOrchestrator
{
    private readonly InventoryDbContext _inventory;
    private readonly StockMovementPoster _poster;
    private readonly IWarehouseBranchResolver _warehouseBranchResolver;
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
    /// Hardcoded approval threshold for Transfer documents (Option B, INV-041).
    /// Transfers above this value require approval; same-branch transfers below
    /// are auto-approved. Inter-branch transfers always require approval (BRN-021).
    /// </summary>
    private const decimal TransferApprovalThresholdValue = 5000m;

    public TransferOrchestrator(
        InventoryDbContext inventory,
        StockMovementPoster poster,
        IWarehouseBranchResolver warehouseBranchResolver,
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
        _warehouseBranchResolver = warehouseBranchResolver;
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
    /// Creates a Transfer in Draft status. Validates branch access for both warehouses.
    /// </summary>
    public async Task<Guid> CreateTransferAsync(
        Guid sourceWarehouseId,
        Guid sourceLocationId,
        Guid destWarehouseId,
        Guid destLocationId,
        Guid productId,
        decimal qty,
        CancellationToken ct = default)
    {
        if (qty <= 0m)
        {
            throw new ArgumentException("Transfer quantity must be positive.", nameof(qty));
        }

        Guid? sourceBranchId = await _warehouseBranchResolver.GetBranchIdAsync(sourceWarehouseId, ct);
        Guid? destBranchId = await _warehouseBranchResolver.GetBranchIdAsync(destWarehouseId, ct);

        if (sourceBranchId is null)
        {
            throw new InvalidOperationException("Source warehouse not found.");
        }
        if (destBranchId is null)
        {
            throw new InvalidOperationException("Destination warehouse not found.");
        }

        _branchGuard.RequireAccess(sourceBranchId.Value);
        _branchGuard.RequireAccess(destBranchId.Value);

        var currentUserId = _currentUser.UserId ?? Guid.Empty;
        var transfer = new Transfer
        {
            TransferId = Guid.NewGuid(),
            SourceWarehouseId = sourceWarehouseId,
            SourceLocationId = sourceLocationId,
            DestWarehouseId = destWarehouseId,
            DestLocationId = destLocationId,
            ProductId = productId,
            Qty = qty,
            ShippedQty = 0m,
            ReceivedQty = 0m,
            Status = Transfer.Statuses.Draft,
            BranchId = sourceBranchId.Value,
            DestBranchId = destBranchId.Value,
            CreatedAt = DateTimeOffset.UtcNow,
            CreatedByUserId = currentUserId,
        };

        _inventory.Transfers.Add(transfer);
        await _inventory.SaveChangesAsync(ct);

        return transfer.TransferId;
    }

    /// <summary>
    /// Submits a Draft transfer for approval (INV-041, BRN-021).
    /// Computes monetary value = |qty| × WAC (frozen at submit time).
    /// Inter-branch transfers always require approval (PendingApproval) per BRN-021.
    /// Same-branch transfers above the hardcoded threshold require approval;
    /// below threshold auto-approve. Records the creator (CreatedByUserId).
    /// </summary>
    public async Task SubmitForApprovalAsync(Guid transferId, string idempotencyKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new ArgumentException("Idempotency key is required.", nameof(idempotencyKey));
        }

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("submit", idempotencyKey);
        string hash = ComputeSubmitHash(transferId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on transfer submit (IDEM-04).");

            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        Transfer? transfer = await _inventory.Transfers
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(t => t.TransferId == transferId, ct);
        if (transfer is null)
        {
            throw new InvalidOperationException("Transfer not found.");
        }
        _branchGuard.RequireAccess(transfer.BranchId);

        if (transfer.Status != Transfer.Statuses.Draft)
        {
            throw new InvalidOperationException("Only Draft transfers can be submitted for approval.");
        }

        // Compute transfer value for threshold evaluation
        ProductCost? cost = await _inventory.ProductCosts
            .FirstOrDefaultAsync(pc => pc.ProductId == transfer.ProductId && pc.WarehouseId == transfer.SourceWarehouseId, ct);

        decimal transferValue;
        if (cost is null)
        {
            // Fail-closed: missing product cost → require approval (INV-041)
            transferValue = TransferApprovalThresholdValue + 1m;
        }
        else
        {
            transferValue = Math.Abs(transfer.Qty) * cost.AvgCost;
        }

        bool isInterBranch = transfer.DestBranchId.HasValue && transfer.DestBranchId.Value != transfer.BranchId;

        // BRN-021: inter-branch transfers always require approval.
        // INV-041: same-branch transfers above threshold require approval.
        var currentUserId = _currentUser.UserId ?? Guid.Empty;
        bool requiresApproval = isInterBranch || transferValue > TransferApprovalThresholdValue;

        if (requiresApproval)
        {
            transfer.Status = Transfer.Statuses.PendingApproval;
            transfer.UpdatedAt = DateTimeOffset.UtcNow;

            await _audit.WriteAsync(
                actorType: "User",
                actorId: currentUserId.ToString(),
                action: "TransferSubmittedForApproval",
                entityType: "Transfer",
                entityId: transfer.TransferId.ToString(),
                branchId: transfer.BranchId.ToString(),
                detailsJson: JsonSerializer.Serialize(new
                {
                    transferValue,
                    destBranchId = transfer.DestBranchId,
                    isInterBranch,
                    requiresApproval,
                    threshold = TransferApprovalThresholdValue,
                }),
                ct);
        }
        else
        {
            // Below threshold, same-branch: auto-approve
            transfer.Status = Transfer.Statuses.Approved;
            transfer.ApprovedByUserId = currentUserId;
            transfer.UpdatedAt = DateTimeOffset.UtcNow;

            await _audit.WriteAsync(
                actorType: "User",
                actorId: currentUserId.ToString(),
                action: "TransferAutoApproved",
                entityType: "Transfer",
                entityId: transfer.TransferId.ToString(),
                branchId: transfer.BranchId.ToString(),
                detailsJson: JsonSerializer.Serialize(new { transferValue, reason = "Below approval threshold, same-branch transfer" }),
                ct);
        }

        await _inventory.SaveChangesAsync(ct);

        await _idempotency.CompleteAsync(key, null, ct);

        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Approves a Draft or PendingApproval transfer using direct Option B gating.
    /// Requires permission perm:approval.approve, branch access, and no self-approval (PLT-032).
    /// For inter-branch transfers (BRN-021): approver must have access to both branches or company-wide.
    /// Idempotent by <paramref name="idempotencyKey"/>.
    /// </summary>
    public async Task ApproveTransferAsync(Guid transferId, string idempotencyKey, string comment, CancellationToken ct = default)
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
        string hash = ComputeApproveHash(transferId, comment);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on transfer approve (IDEM-04).");

            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        Transfer? transfer = await _inventory.Transfers
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(t => t.TransferId == transferId, ct);
        if (transfer is null)
        {
            throw new InvalidOperationException("Transfer not found.");
        }

        var currentUserId = _currentUser.UserId ?? Guid.Empty;

        // Permission: perm:approval.approve (Option B single permission)
        bool hasPermission = await _permissionResolver.HasPermissionAsync(currentUserId, PermissionCodes.ApprovalApprove, ct);
        if (!hasPermission)
        {
            throw new UnauthorizedAccessException($"Missing required permission: {PermissionCodes.ApprovalApprove} (PLT-034).");
        }

        // Branch access: for inter-branch transfers, either source or dest branch
        // manager can approve their respective request. For same-branch transfers,
        // the transfer's branch is required.
        if (transfer.DestBranchId is { } destBranchId && destBranchId != transfer.BranchId)
        {
            bool canAccessSource = _branchGuard.TryRequireAccess(transfer.BranchId);
            bool canAccessDest = _branchGuard.TryRequireAccess(destBranchId);

            // BRN-021: company-wide approver can approve both branches at once.
            bool isCompanyWide = _branchGuard.CanAccessAllBranches;

            if (!isCompanyWide && !(canAccessSource && canAccessDest))
            {
                throw new UnauthorizedAccessException(
                    "Inter-branch transfer approval requires access to both branches or company-wide scope (BRN-021).");
            }
        }
        else
        {
            _branchGuard.RequireAccess(transfer.BranchId);
        }

        if (transfer.Status == Transfer.Statuses.PendingApproval)
        {
            // PLT-032: No self-approval — creator cannot approve their own document.
            if (transfer.CreatedByUserId.HasValue && transfer.CreatedByUserId.Value == currentUserId)
            {
                throw new UnauthorizedAccessException("Creator cannot approve their own transfer (PLT-032).");
            }

            transfer.Status = Transfer.Statuses.Approved;
            transfer.ApprovedByUserId = currentUserId;
            transfer.UpdatedAt = DateTimeOffset.UtcNow;

            await _audit.WriteAsync(
                actorType: "User",
                actorId: currentUserId.ToString(),
                action: "TransferApproved",
                entityType: "Transfer",
                entityId: transfer.TransferId.ToString(),
                branchId: transfer.BranchId.ToString(),
                detailsJson: JsonSerializer.Serialize(new
                {
                    destBranchId = transfer.DestBranchId,
                    isInterBranch = transfer.DestBranchId.HasValue && transfer.DestBranchId.Value != transfer.BranchId,
                    finalTransferStatus = transfer.Status,
                    comment,
                }),
                ct);
        }
        else if (transfer.Status == Transfer.Statuses.Draft)
        {
            // Direct approval (below threshold case, already submitted as Approved?)
            // Draft transfers that reach here were not submitted for approval.
            // PLT-032: No self-approval.
            if (transfer.CreatedByUserId.HasValue && transfer.CreatedByUserId.Value == currentUserId)
            {
                throw new UnauthorizedAccessException("Creator cannot approve their own transfer (PLT-032).");
            }

            transfer.Status = Transfer.Statuses.Approved;
            transfer.ApprovedByUserId = currentUserId;
            transfer.UpdatedAt = DateTimeOffset.UtcNow;

            await _audit.WriteAsync(
                actorType: "User",
                actorId: currentUserId.ToString(),
                action: "TransferDirectApproved",
                entityType: "Transfer",
                entityId: transfer.TransferId.ToString(),
                branchId: transfer.BranchId.ToString(),
                detailsJson: JsonSerializer.Serialize(new { comment }),
                ct);
        }
        else
        {
            throw new InvalidOperationException("Only Draft or Pending Approval transfers can be approved.");
        }

        await _inventory.SaveChangesAsync(ct);

        await _idempotency.CompleteAsync(key, null, ct);

        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Rejects a transfer at any pre-shipped state (Draft, PendingApproval, Approved → Rejected).
    /// Requires permission perm:approval.approve and branch access. For inter-branch transfers
    /// (BRN-021): approver must have access to both branches or company-wide.
    /// Idempotent by <paramref name="idempotencyKey"/>.
    /// </summary>
    public async Task RejectTransferAsync(Guid transferId, string idempotencyKey, string comment, CancellationToken ct = default)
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
        string hash = ComputeRejectHash(transferId, comment);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on transfer reject (IDEM-04).");

            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        Transfer? transfer = await _inventory.Transfers
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(t => t.TransferId == transferId, ct);
        if (transfer is null)
        {
            throw new InvalidOperationException("Transfer not found.");
        }

        var currentUserId = _currentUser.UserId ?? Guid.Empty;

        // Permission: perm:approval.approve (Option B single permission)
        bool hasPermission = await _permissionResolver.HasPermissionAsync(currentUserId, PermissionCodes.ApprovalApprove, ct);
        if (!hasPermission)
        {
            throw new UnauthorizedAccessException($"Missing required permission: {PermissionCodes.ApprovalApprove} (PLT-034).");
        }

        // Branch access: for inter-branch transfers, either source or dest branch
        // manager can reject. Company-wide approver can reject both branches.
        if (transfer.DestBranchId is { } destBranchId && destBranchId != transfer.BranchId)
        {
            bool canAccessSource = _branchGuard.TryRequireAccess(transfer.BranchId);
            bool canAccessDest = _branchGuard.TryRequireAccess(destBranchId);
            bool isCompanyWide = _branchGuard.CanAccessAllBranches;

            if (!isCompanyWide && !(canAccessSource && canAccessDest))
            {
                throw new UnauthorizedAccessException(
                    "Inter-branch transfer rejection requires access to both branches or company-wide scope (BRN-021).");
            }
        }
        else
        {
            _branchGuard.RequireAccess(transfer.BranchId);
        }

        if (transfer.Status == Transfer.Statuses.InTransit || transfer.Status == Transfer.Statuses.Received || transfer.Status == Transfer.Statuses.Closed || transfer.Status == Transfer.Statuses.Cancelled || transfer.Status == Transfer.Statuses.Rejected)
        {
            throw new InvalidOperationException("Shipped, received, closed, cancelled, or rejected transfers cannot be rejected.");
        }

        if (transfer.Status == Transfer.Statuses.PendingApproval)
        {
            // PLT-032: No self-approval — creator cannot reject their own document.
            if (transfer.CreatedByUserId.HasValue && transfer.CreatedByUserId.Value == currentUserId)
            {
                throw new UnauthorizedAccessException("Creator cannot reject their own transfer (PLT-032).");
            }

            transfer.Status = Transfer.Statuses.Rejected;
            transfer.UpdatedAt = DateTimeOffset.UtcNow;

            await _audit.WriteAsync(
                actorType: "User",
                actorId: currentUserId.ToString(),
                action: "TransferRejected",
                entityType: "Transfer",
                entityId: transfer.TransferId.ToString(),
                branchId: transfer.BranchId.ToString(),
                detailsJson: JsonSerializer.Serialize(new
                {
                    destBranchId = transfer.DestBranchId,
                    isInterBranch = transfer.DestBranchId.HasValue && transfer.DestBranchId.Value != transfer.BranchId,
                    finalTransferStatus = transfer.Status,
                    comment,
                }),
                ct);
        }
        else
        {
            // Direct rejection (Draft or Approved without approval request)
            // PLT-032: No self-approval.
            if (transfer.CreatedByUserId.HasValue && transfer.CreatedByUserId.Value == currentUserId)
            {
                throw new UnauthorizedAccessException("Creator cannot reject their own transfer (PLT-032).");
            }

            transfer.Status = Transfer.Statuses.Rejected;
            transfer.UpdatedAt = DateTimeOffset.UtcNow;

            await _audit.WriteAsync(
                actorType: "User",
                actorId: currentUserId.ToString(),
                action: "TransferDirectRejected",
                entityType: "Transfer",
                entityId: transfer.TransferId.ToString(),
                branchId: transfer.BranchId.ToString(),
                detailsJson: JsonSerializer.Serialize(new { comment }),
                ct);
        }

        await _inventory.SaveChangesAsync(ct);

        await _idempotency.CompleteAsync(key, null, ct);

        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Returns a PendingApproval transfer for changes (PendingApproval → Draft).
    /// Requires permission perm:approval.approve and branch access.
    /// For inter-branch transfers (BRN-021): approver must have access to both branches or company-wide.
    /// Idempotent by <paramref name="idempotencyKey"/>.
    /// </summary>
    public async Task ReturnForChangeAsync(Guid transferId, string idempotencyKey, string comment, CancellationToken ct = default)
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
        string hash = ComputeReturnHash(transferId, comment);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on transfer return-for-change (IDEM-04).");

            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        Transfer? transfer = await _inventory.Transfers
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(t => t.TransferId == transferId, ct);
        if (transfer is null)
        {
            throw new InvalidOperationException("Transfer not found.");
        }

        var currentUserId = _currentUser.UserId ?? Guid.Empty;

        // Permission: perm:approval.approve (Option B single permission)
        bool hasPermission = await _permissionResolver.HasPermissionAsync(currentUserId, PermissionCodes.ApprovalApprove, ct);
        if (!hasPermission)
        {
            throw new UnauthorizedAccessException($"Missing required permission: {PermissionCodes.ApprovalApprove} (PLT-034).");
        }

        // Branch access: for inter-branch transfers, either source or dest branch
        // manager can return for change. Company-wide approver can do both.
        if (transfer.DestBranchId is { } destBranchId && destBranchId != transfer.BranchId)
        {
            bool canAccessSource = _branchGuard.TryRequireAccess(transfer.BranchId);
            bool canAccessDest = _branchGuard.TryRequireAccess(destBranchId);
            bool isCompanyWide = _branchGuard.CanAccessAllBranches;

            if (!isCompanyWide && !(canAccessSource && canAccessDest))
            {
                throw new UnauthorizedAccessException(
                    "Inter-branch transfer return-for-change requires access to both branches or company-wide scope (BRN-021).");
            }
        }
        else
        {
            _branchGuard.RequireAccess(transfer.BranchId);
        }

        if (transfer.Status != Transfer.Statuses.PendingApproval)
        {
            throw new InvalidOperationException("Only PendingApproval transfers can be returned for change.");
        }

        // PLT-032: No self-approval — creator cannot return their own document.
        if (transfer.CreatedByUserId.HasValue && transfer.CreatedByUserId.Value == currentUserId)
        {
            throw new UnauthorizedAccessException("Creator cannot return their own transfer for change (PLT-032).");
        }

        // For BRN-021: returning ONE request returns the entire transfer to Draft
        transfer.Status = Transfer.Statuses.Draft;
        transfer.UpdatedAt = DateTimeOffset.UtcNow;

        await _audit.WriteAsync(
            actorType: "User",
            actorId: currentUserId.ToString(),
            action: "TransferReturnedForChange",
            entityType: "Transfer",
            entityId: transfer.TransferId.ToString(),
            branchId: transfer.BranchId.ToString(),
                detailsJson: JsonSerializer.Serialize(new
                {
                    destBranchId = transfer.DestBranchId,
                    isInterBranch = transfer.DestBranchId.HasValue && transfer.DestBranchId.Value != transfer.BranchId,
                    finalTransferStatus = transfer.Status,
                    comment,
                }),
                ct);

        await _inventory.SaveChangesAsync(ct);

        await _idempotency.CompleteAsync(key, null, ct);

        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Ships an Approved transfer.
    /// Same-warehouse: TransferOut + TransferIn posted atomically → Closed.
    /// Inter-warehouse: TransferOut posted → In Transit.
    /// </summary>
    public Task ShipTransferAsync(Guid transferId, CancellationToken ct = default)
    {
        // D-14 §6 / brief §15 defect #2 remediation: whole-operation 1205 retry
        // in a fresh scope (fresh DbContexts); poster claims roll back with the
        // victim TXN and are re-claimed on replay.
        if (_scopeFactory is null)
        {
            return ShipTransferOnceAsync(transferId, ct);
        }

        // Attempt 0 runs in the ambient scope (happy-path semantics unchanged);
        // only a genuine 1205 replay runs fresh-scope, where the victim
        // context's tracked entities must not be reused (D-14 §6).
        return DeadlockRetry.RunAsync(async (attempt, token) =>
        {
            if (attempt == 0)
            {
                await ShipTransferOnceAsync(transferId, token);
                return;
            }

            using var scope = _scopeFactory.CreateScope();
            BranchScopePropagation.Apply(scope.ServiceProvider, _currentBranchScope);
            var self = scope.ServiceProvider.GetRequiredService<TransferOrchestrator>();
            await self.ShipTransferOnceAsync(transferId, token);
        }, ReservationService.IsDeadlock, DeadlockRetry.DefaultMaxRetries, ct);
    }

    private async Task ShipTransferOnceAsync(Guid transferId, CancellationToken ct = default)
    {
        Transfer? transfer = await _inventory.Transfers.FindAsync([transferId], ct);
        if (transfer is null)
        {
            throw new InvalidOperationException("Transfer not found.");
        }
        await _inventory.Entry(transfer).ReloadAsync(ct);
        if (transfer.Status != Transfer.Statuses.Approved)
        {
            throw new InvalidOperationException("Only Approved transfers can be shipped.");
        }

        if (transfer.SourceWarehouseId == transfer.DestWarehouseId)
        {
            await ShipSameWarehouseAsync(transfer, ct);
        }
        else
        {
            await ShipInterWarehouseAsync(transfer, ct);
        }
    }

    private async Task ShipSameWarehouseAsync(Transfer transfer, CancellationToken ct)
    {
        await using IDbSession session = await _sessionFactory.BeginAsync();

        // TransferOut at source WAC
        StockMovement transferOut = new StockMovement
        {
            MovementId = Guid.NewGuid(),
            MovementType = StockMovement.MovementTypes.TransferOut,
            ProductId = transfer.ProductId,
            WarehouseId = transfer.SourceWarehouseId,
            LocationId = transfer.SourceLocationId,
            Qty = -transfer.Qty,
            UnitCost = 0m,
            SourceDocumentType = "Transfer",
            SourceDocumentId = transfer.TransferId,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        string shipKey = $"transfer:{transfer.TransferId}:ship";
        string shipHash = ComputePayloadHash(transferOut);
        await _poster.PostAsync(transferOut, shipKey, shipHash, ct);

        // Source WAC is mutated onto transferOut.UnitCost by the poster (ApplyWacLogic)
        decimal sourceWac = transferOut.UnitCost;

        // TransferIn at source WAC, same warehouse
        StockMovement transferIn = new StockMovement
        {
            MovementId = Guid.NewGuid(),
            MovementType = StockMovement.MovementTypes.TransferIn,
            ProductId = transfer.ProductId,
            WarehouseId = transfer.DestWarehouseId,
            LocationId = transfer.DestLocationId,
            Qty = transfer.Qty,
            UnitCost = sourceWac,
            SourceDocumentType = "Transfer",
            SourceDocumentId = transfer.TransferId,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        string receiveKey = $"transfer:{transfer.TransferId}:receive:{transfer.TransferId}";
        string receiveHash = ComputePayloadHash(transferIn);
        await _poster.PostAsync(transferIn, receiveKey, receiveHash, ct);

        // Both legs posted atomically
        transfer.ShippedQty = transfer.Qty;
        transfer.ReceivedQty = transfer.Qty;
        transfer.Status = Transfer.Statuses.Closed;
        transfer.UpdatedAt = DateTimeOffset.UtcNow;

        await _inventory.SaveChangesAsync(ct);

        await session.CommitAsync(ct);
    }

    private async Task ShipInterWarehouseAsync(Transfer transfer, CancellationToken ct)
    {
        await using IDbSession session = await _sessionFactory.BeginAsync();

        StockMovement transferOut = new StockMovement
        {
            MovementId = Guid.NewGuid(),
            MovementType = StockMovement.MovementTypes.TransferOut,
            ProductId = transfer.ProductId,
            WarehouseId = transfer.SourceWarehouseId,
            LocationId = transfer.SourceLocationId,
            Qty = -transfer.Qty,
            UnitCost = 0m,
            SourceDocumentType = "Transfer",
            SourceDocumentId = transfer.TransferId,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        string shipKey = $"transfer:{transfer.TransferId}:ship";
        string shipHash = ComputePayloadHash(transferOut);
        await _poster.PostAsync(transferOut, shipKey, shipHash, ct);

        transfer.ShippedQty = transfer.Qty;
        transfer.Status = Transfer.Statuses.InTransit;
        transfer.UpdatedAt = DateTimeOffset.UtcNow;

        await _inventory.SaveChangesAsync(ct);

        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Receives a partial or full qty at the destination (inter-warehouse).
    /// Locks the Transfer row with HOLDLOCK, enforces destination branch access (BRN-012),
    /// verifies replayed receives match the original payload (IDEM-04 on mismatch), validates
    /// no over-receipt, posts TransferIn at source WAC, increments ReceivedQty, advances
    /// status to Received / Closed.
    /// </summary>
    public Task ReceiveTransferAsync(
        Guid transferId,
        Guid receiveId,
        decimal requestedQty,
        CancellationToken ct = default)
    {
        // D-14 §6 / brief §15 defect #2 remediation: whole-operation 1205 retry
        // in a fresh scope; the receive idempotency claim rolls back with the
        // victim TXN and is re-claimed on replay (IDEM-04 replay pre-check also
        // re-reads committed state on the fresh context).
        if (_scopeFactory is null)
        {
            return ReceiveTransferOnceAsync(transferId, receiveId, requestedQty, ct);
        }

        // Attempt 0 runs in the ambient scope (happy-path semantics unchanged);
        // only a genuine 1205 replay runs fresh-scope, where the victim
        // context's tracked entities must not be reused (D-14 §6).
        return DeadlockRetry.RunAsync(async (attempt, token) =>
        {
            if (attempt == 0)
            {
                await ReceiveTransferOnceAsync(transferId, receiveId, requestedQty, token);
                return;
            }

            using var scope = _scopeFactory.CreateScope();
            BranchScopePropagation.Apply(scope.ServiceProvider, _currentBranchScope);
            var self = scope.ServiceProvider.GetRequiredService<TransferOrchestrator>();
            await self.ReceiveTransferOnceAsync(transferId, receiveId, requestedQty, token);
        }, ReservationService.IsDeadlock, DeadlockRetry.DefaultMaxRetries, ct);
    }

    private async Task ReceiveTransferOnceAsync(
        Guid transferId,
        Guid receiveId,
        decimal requestedQty,
        CancellationToken ct = default)
    {
        if (requestedQty <= 0m)
        {
            throw new ArgumentException("Receive quantity must be positive.", nameof(requestedQty));
        }

        await using IDbSession session = await _sessionFactory.BeginAsync();

        // Lock the Transfer row to serialize concurrent receives for the same transfer
        Transfer? transfer = await _inventory.Transfers
            .FromSqlInterpolated($"SELECT * FROM inventory.Transfer WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE TransferId = {transferId}")
            .AsTracking()
            .FirstOrDefaultAsync(ct);

        if (transfer is null)
        {
            throw new InvalidOperationException("Transfer not found.");
        }

        // BRN-012: enforce destination branch access before receiving (404 if out of scope).
        Guid? destBranchId = await _warehouseBranchResolver.GetBranchIdAsync(transfer.DestWarehouseId, ct);
        if (destBranchId is null)
        {
            throw new BranchNotFoundException($"Destination warehouse {transfer.DestWarehouseId} not found (BRN-012).");
        }
        _branchGuard.RequireAccess(destBranchId.Value);

        // Source WAC from the original TransferOut movement (deterministic per transfer).
        StockMovement? transferOut = await _inventory.StockMovements
            .FirstOrDefaultAsync(
                m => m.SourceDocumentType == "Transfer"
                    && m.SourceDocumentId == transfer.TransferId
                    && m.MovementType == StockMovement.MovementTypes.TransferOut,
                ct);

        if (transferOut is null)
        {
            throw new InvalidOperationException("TransferOut movement not found.");
        }

        decimal sourceWac = transferOut.UnitCost;

        // Replay pre-check: if a TransferIn movement with this SourceDocumentId already exists,
        // verify the incoming request matches the original payload. Same payload → original
        // successful result (no-op); different payload → deterministic IDEM-04 conflict.
        StockMovement? existingReceive = await _inventory.StockMovements
            .FirstOrDefaultAsync(
                m => m.SourceDocumentId == receiveId
                    && m.MovementType == StockMovement.MovementTypes.TransferIn,
                ct);

        if (existingReceive is not null)
        {
            // Verify the incoming request matches the original payload. Uses value equality
            // (not a string hash) so decimal scale from the DB column (Qty 18,4 / UnitCost 18,8)
            // cannot cause a false mismatch against the in-memory request values.
            bool samePayload =
                existingReceive.MovementType == StockMovement.MovementTypes.TransferIn
                && existingReceive.ProductId == transfer.ProductId
                && existingReceive.WarehouseId == transfer.DestWarehouseId
                && existingReceive.LocationId == transfer.DestLocationId
                && existingReceive.Qty == requestedQty
                && existingReceive.UnitCost == sourceWac
                && existingReceive.SourceDocumentType == "Transfer"
                && existingReceive.SourceDocumentId == receiveId;

            if (!samePayload)
            {
                throw new InvalidOperationException(
                    "Idempotency payload mismatch on transfer receive (IDEM-04).");
            }

            // Same key + same payload: the receive already succeeded — return the original result.
            await session.CommitAsync(ct);
            return;
        }

        // Not a replay: validate status and quantity
        if (transfer.Status != Transfer.Statuses.InTransit && transfer.Status != Transfer.Statuses.Received)
        {
            throw new InvalidOperationException("Transfer must be In Transit or Received to receive.");
        }

        decimal remainingQty = transfer.ShippedQty - transfer.ReceivedQty;
        if (requestedQty > remainingQty)
        {
            throw new InvalidOperationException("Receive quantity exceeds remaining shipped quantity.");
        }

        StockMovement transferIn = BuildTransferInMovement(transfer, receiveId, requestedQty, sourceWac);

        string receiveKey = $"transfer:{transfer.TransferId}:receive:{receiveId}";
        string receiveHash = ComputePayloadHash(transferIn);
        await _poster.PostAsync(transferIn, receiveKey, receiveHash, ct);

        // Newly posted: increment cumulative received qty
        transfer.ReceivedQty += requestedQty;

        if (transfer.ReceivedQty >= transfer.ShippedQty)
        {
            transfer.Status = Transfer.Statuses.Closed;
        }
        else
        {
            transfer.Status = Transfer.Statuses.Received;
        }
        transfer.UpdatedAt = DateTimeOffset.UtcNow;

        await _inventory.SaveChangesAsync(ct);

        await session.CommitAsync(ct);
    }

    private static StockMovement BuildTransferInMovement(
        Transfer transfer, Guid receiveId, decimal requestedQty, decimal sourceWac)
    {
        return new StockMovement
        {
            MovementId = Guid.NewGuid(),
            MovementType = StockMovement.MovementTypes.TransferIn,
            ProductId = transfer.ProductId,
            WarehouseId = transfer.DestWarehouseId,
            LocationId = transfer.DestLocationId,
            Qty = requestedQty,
            UnitCost = sourceWac,
            SourceDocumentType = "Transfer",
            SourceDocumentId = receiveId,
            CreatedAt = DateTimeOffset.UtcNow,
        };
    }

    /// <summary>
    /// Cancels a Draft or Approved transfer. No movements are posted.
    /// </summary>
    public async Task CancelTransferAsync(Guid transferId, CancellationToken ct = default)
    {
        Transfer? transfer = await _inventory.Transfers.FindAsync([transferId], ct);
        if (transfer is null)
        {
            throw new InvalidOperationException("Transfer not found.");
        }
        await _inventory.Entry(transfer).ReloadAsync(ct);
        _branchGuard.RequireAccess(transfer.BranchId);
        if (transfer.Status != Transfer.Statuses.Draft && transfer.Status != Transfer.Statuses.Approved)
        {
            throw new InvalidOperationException("Only Draft or Approved transfers can be cancelled.");
        }

        transfer.Status = Transfer.Statuses.Cancelled;
        transfer.UpdatedAt = DateTimeOffset.UtcNow;

        await _inventory.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Closes a transfer. Requires ReceivedQty == ShippedQty, or a posted
    /// transfer-shortfall adjustment (INV-032) to reconcile the difference.
    /// </summary>
    public async Task CloseTransferAsync(Guid transferId, CancellationToken ct = default)
    {
        Transfer? transfer = await _inventory.Transfers.FindAsync([transferId], ct);
        if (transfer is null)
        {
            throw new InvalidOperationException("Transfer not found.");
        }
        await _inventory.Entry(transfer).ReloadAsync(ct);
        _branchGuard.RequireAccess(transfer.BranchId);
        if (transfer.Status == Transfer.Statuses.Cancelled || transfer.Status == Transfer.Statuses.Closed)
        {
            throw new InvalidOperationException("Cannot close a Cancelled or already-Closed transfer.");
        }
        if (transfer.Status != Transfer.Statuses.InTransit && transfer.Status != Transfer.Statuses.Received)
        {
            throw new InvalidOperationException("Only In Transit or Received transfers can be closed.");
        }

        bool fullyReceived = transfer.ReceivedQty >= transfer.ShippedQty;

        if (!fullyReceived)
        {
            bool hasShortfallAdjustment = await _inventory.Adjustments
                .AnyAsync(
                    a => a.SourceDocumentType == "Transfer"
                        && a.SourceDocumentId == transfer.TransferId
                        && a.Status == Adjustment.Statuses.Posted,
                    ct);

            if (!hasShortfallAdjustment)
            {
                throw new InvalidOperationException(
                    "Cannot close: transfer shortfall not reconciled. Create a posted transfer-shortfall adjustment first (INV-032).");
            }
        }

        transfer.Status = Transfer.Statuses.Closed;
        transfer.UpdatedAt = DateTimeOffset.UtcNow;

        await _inventory.SaveChangesAsync(ct);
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

    // Idempotency helpers

    private string BuildKey(string action, string idempotencyKey)
    {
        return $"transfer:{action}:{idempotencyKey}";
    }

    private string ComputeSubmitHash(Guid transferId)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"submit:{transferId}")));
    }

    private string ComputeApproveHash(Guid transferId, string comment)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"approve:{transferId}:{comment}")));
    }

    private string ComputeRejectHash(Guid transferId, string comment)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"reject:{transferId}:{comment}")));
    }

    private string ComputeReturnHash(Guid transferId, string comment)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"return:{transferId}:{comment}")));
    }
}