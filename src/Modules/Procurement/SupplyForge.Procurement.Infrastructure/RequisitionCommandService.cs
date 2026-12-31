using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SupplyForge.MasterData.Contracts.Warehouse;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Procurement.Infrastructure.Data;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Outbox;
using SupplyForge.Shared.Sequencing;

namespace SupplyForge.Procurement.Infrastructure;

/// <summary>
/// Command service for the Purchase Requisition lifecycle (PRC-001, PRC-002, PRC-003).
/// A2-1b implements Create (Draft), Submit (Draft → Submitted, allocates the
/// document number and enqueues a <c>RequisitionSubmitted</c> outbox event),
/// Cancel (Draft → Cancelled, audit-only) and the approval transitions
/// Approve / Reject / ReturnForChange (Submitted or PendingApproval →
/// Approved / Rejected / Returned for Change) per ADR-007 Option B: permission
/// <c>perm:approval.approve</c>, branch/company scope, no self-approval
/// (PLT-032), stale-state rejection, rowversion concurrency, idempotency and
/// atomic audit + ADR-007 outbox writes. Submission never auto-approves — with
/// the Q-9 threshold undefined, approval is always an explicit decision.
/// <para>
/// Every command runs inside one ambient transaction (ADR-003, MOD-TXN-01):
/// the procurement mutation, the idempotency claim, the document sequence
/// allocation, the outbox enqueue and the audit write all commit or roll back
/// together. A failure rolls back every side effect, including the idempotency
/// claim (MOD-3, IDEM-03).
/// </para>
/// <para>
/// Create is idempotent by <c>idempotencyKey</c>: the requisition id is derived
/// deterministically from the key, so a replay with the same key and payload
/// returns the same id without a second insert (IDEM-03).
/// </para>
/// </summary>
public sealed class RequisitionCommandService
{
    private const string SequenceScope = "procurement";
    private const string SequencePrefix = "REQ";
    private const int SequencePadWidth = 6;

    private readonly ProcurementDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly ICorrelationIdProvider _correlationIdProvider;
    private readonly IIdempotencyStore _idempotency;
    private readonly IOutbox _outbox;
    private readonly IDocumentSequenceService _sequences;
    private readonly IWarehouseBranchResolver _warehouseBranchResolver;
    private readonly IBranchGuard _branchGuard;
    private readonly IPermissionResolver _permissionResolver;
    private readonly IAuditWriter _audit;
    private readonly IDbSessionFactory _sessionFactory;

    public RequisitionCommandService(
        ProcurementDbContext db,
        ICurrentUser currentUser,
        ICorrelationIdProvider correlationIdProvider,
        IIdempotencyStore idempotency,
        IOutbox outbox,
        IDocumentSequenceService sequences,
        IWarehouseBranchResolver warehouseBranchResolver,
        IBranchGuard branchGuard,
        IPermissionResolver permissionResolver,
        IAuditWriter audit,
        IDbSessionFactory sessionFactory)
    {
        _db = db;
        _currentUser = currentUser;
        _correlationIdProvider = correlationIdProvider;
        _idempotency = idempotency;
        _outbox = outbox;
        _sequences = sequences;
        _warehouseBranchResolver = warehouseBranchResolver;
        _branchGuard = branchGuard;
        _permissionResolver = permissionResolver;
        _audit = audit;
        _sessionFactory = sessionFactory;
    }

    /// <summary>
    /// Creates a Draft requisition with its lines (PRC-001). The destination
    /// warehouse is resolved to a branch (BRN-012); the caller must be able to
    /// access that branch (BRN-011). Idempotent by <paramref name="idempotencyKey"/>:
    /// a replay with the same key and payload returns the original requisition id.
    /// </summary>
    public async Task<Guid> CreateRequisitionAsync(
        CreateRequisitionCommand command,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        ValidateCommand(command);

        Guid? branchId = await _warehouseBranchResolver.GetBranchIdAsync(command.DestinationWarehouseId, ct);
        if (branchId is null)
        {
            throw new BranchNotFoundException(
                $"Destination warehouse {command.DestinationWarehouseId} not found (BRN-012).");
        }

        _branchGuard.RequireAccess(branchId.Value);

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("create", idempotencyKey);
        string hash = ComputeCommandHash(command);
        Guid requisitionId = DeriveRequisitionId(key);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                // Same key + same payload: the requisition already exists with
                // the deterministic id. Confirm and return it (IDEM-03).
                bool exists = await _db.PurchaseRequisitions.AnyAsync(r => r.Id == requisitionId, ct);
                if (!exists)
                {
                    throw new InvalidOperationException(
                        "Idempotency replay found no requisition for the completed key (IDEM-03).");
                }
                await session.CommitAsync(ct);
                return requisitionId;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException(
                    "Idempotency payload mismatch on requisition create (IDEM-04).");

            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException(
                    "A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        var requisition = new PurchaseRequisition
        {
            Id = requisitionId,
            RequisitionNumber = null,
            BranchId = branchId.Value,
            Status = RequisitionStatus.Draft,
            Justification = command.Justification,
            DestinationWarehouseId = command.DestinationWarehouseId,
            CreatedAt = DateTimeOffset.UtcNow,
            CreatedByUserId = _currentUser.UserId,
        };

        foreach (RequisitionLineInput line in command.Lines)
        {
            requisition.Lines.Add(new RequisitionLine
            {
                Id = Guid.NewGuid(),
                PurchaseRequisitionId = requisition.Id,
                ProductId = line.ProductId,
                Qty = line.Qty,
                Unit = line.Unit,
                NeededBy = line.NeededBy,
            });
        }

        _db.PurchaseRequisitions.Add(requisition);
        await _db.SaveChangesAsync(ct);

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "RequisitionCreated",
            entityType: "PurchaseRequisition",
            entityId: requisition.Id.ToString(),
            branchId: requisition.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _idempotency.CompleteAsync(key, null, ct);

        await session.CommitAsync(ct);
        return requisition.Id;
    }

    /// <summary>
    /// Submits a Draft requisition (Draft → Submitted): allocates the document
    /// number (PLT-073a), enqueues a <c>RequisitionSubmitted</c> outbox event
    /// (MOD-3, OUT-01) and writes an audit entry. Idempotent by
    /// <paramref name="idempotencyKey"/> — a replay is a no-op.
    /// </summary>
    public async Task SubmitRequisitionAsync(
        Guid requisitionId,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("submit", idempotencyKey);
        string hash = ComputeIdHash(requisitionId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException(
                    "Idempotency payload mismatch on requisition submit (IDEM-04).");

            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException(
                    "A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        // Load by id ignoring the read filter so a foreign-branch requisition is
        // found and then rejected by RequireAccess (BRN-011/012 → 404), rather
        // than silently reported as missing.
        PurchaseRequisition? requisition = await _db.PurchaseRequisitions
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(r => r.Id == requisitionId, ct);
        if (requisition is null)
        {
            throw new InvalidOperationException("Purchase requisition not found.");
        }

        _branchGuard.RequireAccess(requisition.BranchId);

        if (requisition.Status != RequisitionStatus.Draft)
        {
            throw new InvalidOperationException("Only Draft requisitions can be submitted (PRC-002).");
        }

        string number = await _sequences.NextAsync(SequenceScope, SequencePrefix, SequencePadWidth, ct);
        DateTimeOffset submittedAt = DateTimeOffset.UtcNow;

        requisition.RequisitionNumber = number;
        requisition.Status = RequisitionStatus.Submitted;
        requisition.UpdatedAt = submittedAt;

        string submittedBy = _currentUser.UserId?.ToString() ?? string.Empty;
        string payload = JsonSerializer.Serialize(new
        {
            requisitionId = requisition.Id,
            requisitionNumber = number,
            branchId = requisition.BranchId,
            submittedAt,
            submittedBy,
        });

        await _outbox.EnqueueAsync(
            eventType: "RequisitionSubmitted",
            payloadJson: payload,
            version: 1,
            correlationId: _correlationIdProvider.GetCorrelationId(),
            causationId: null,
            branchId: requisition.BranchId.ToString(),
            ct);

        // ADR-007 §6: emit ApprovalRequested on submission so approvers can route
        // to this requisition. RequisitionSubmitted is retained for existing
        // consumers; both events are emitted in the same ambient transaction.
        string approvalRequestedPayload = JsonSerializer.Serialize(new
        {
            requisitionId = requisition.Id,
            documentType = "Requisition",
            branchId = requisition.BranchId,
            requisitionNumber = number,
            submittedAt,
            submittedBy,
        });

        await _outbox.EnqueueAsync(
            eventType: "ApprovalRequested",
            payloadJson: approvalRequestedPayload,
            version: 1,
            correlationId: _correlationIdProvider.GetCorrelationId(),
            causationId: null,
            branchId: requisition.BranchId.ToString(),
            ct);

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "RequisitionSubmitted",
            entityType: "PurchaseRequisition",
            entityId: requisition.Id.ToString(),
            branchId: requisition.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _db.SaveChangesAsync(ct);

        await _idempotency.CompleteAsync(key, null, ct);

        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Cancels a Draft requisition (Draft → Cancelled). Audit-only — PRC-002
    /// does not require a cancellation outbox event. Idempotent by
    /// <paramref name="idempotencyKey"/> — a replay is a no-op.
    /// </summary>
    public async Task CancelRequisitionAsync(
        Guid requisitionId,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("cancel", idempotencyKey);
        string hash = ComputeIdHash(requisitionId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException(
                    "Idempotency payload mismatch on requisition cancel (IDEM-04).");

            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException(
                    "A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        // Load by id ignoring the read filter so a foreign-branch requisition is
        // found and then rejected by RequireAccess (BRN-011/012 → 404), rather
        // than silently reported as missing.
        PurchaseRequisition? requisition = await _db.PurchaseRequisitions
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(r => r.Id == requisitionId, ct);
        if (requisition is null)
        {
            throw new InvalidOperationException("Purchase requisition not found.");
        }

        _branchGuard.RequireAccess(requisition.BranchId);

        if (requisition.Status != RequisitionStatus.Draft)
        {
            throw new InvalidOperationException("Only Draft requisitions can be cancelled (PRC-002).");
        }

        requisition.Status = RequisitionStatus.Cancelled;
        requisition.UpdatedAt = DateTimeOffset.UtcNow;

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "RequisitionCancelled",
            entityType: "PurchaseRequisition",
            entityId: requisition.Id.ToString(),
            branchId: requisition.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _db.SaveChangesAsync(ct);

        await _idempotency.CompleteAsync(key, null, ct);

        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Approves a Submitted (or PendingApproval) requisition (Submitted →
    /// Approved, PRC-002). Requires permission <c>perm:approval.approve</c>
    /// (Option B single permission, PLT-034), branch access to the requisition's
    /// branch (BRN-011/012; company-wide or system scope pass), and no
    /// self-approval — the creator cannot approve their own requisition (PLT-032).
    /// Writes an audit entry and enqueues an <c>ApprovalDecided</c> outbox event
    /// (ADR-007, OUT-01) atomically with the state change. Idempotent by
    /// <paramref name="idempotencyKey"/>; a concurrent loser fails on the
    /// rowversion (INV-041/PLT-032) and is converted to a deterministic
    /// <see cref="InvalidOperationException"/>.
    /// <para>
    /// Fail-closed on the Q-9 threshold: requisitions carry no monetary value at
    /// the requisition stage and no owner-approved threshold exists, so Submit
    /// never auto-approves — approval is always an explicit decision here.
    /// </para>
    /// </summary>
    public async Task ApproveRequisitionAsync(
        Guid requisitionId,
        string idempotencyKey,
        string comment,
        CancellationToken ct = default)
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
        string hash = ComputeDecisionHash("approve", requisitionId, comment);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException(
                    "Idempotency payload mismatch on requisition approve (IDEM-04).");

            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException(
                    "A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        // Load by id ignoring the read filter so a foreign-branch requisition is
        // found and then rejected by RequireAccess (BRN-011/012 → 404).
        PurchaseRequisition? requisition = await _db.PurchaseRequisitions
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(r => r.Id == requisitionId, ct);
        if (requisition is null)
        {
            throw new InvalidOperationException("Purchase requisition not found.");
        }

        Guid currentUserId = _currentUser.UserId ?? Guid.Empty;

        // Permission: perm:approval.approve (Option B single permission)
        bool hasPermission = await _permissionResolver.HasPermissionAsync(
            currentUserId, PermissionCodes.ApprovalApprove, ct);
        if (!hasPermission)
        {
            throw new UnauthorizedAccessException(
                $"Missing required permission: {PermissionCodes.ApprovalApprove} (PLT-034).");
        }

        // Branch access: the requisition's owning branch (or system/company-wide).
        _branchGuard.RequireAccess(requisition.BranchId);

        if (requisition.Status is RequisitionStatus.Submitted or RequisitionStatus.PendingApproval)
        {
            // PLT-032: No self-approval — creator cannot approve their own document.
            if (requisition.CreatedByUserId.HasValue && requisition.CreatedByUserId.Value == currentUserId)
            {
                throw new UnauthorizedAccessException(
                    "Creator cannot approve their own requisition (PLT-032).");
            }

            requisition.Status = RequisitionStatus.Approved;
            requisition.ApprovedByUserId = currentUserId;
            requisition.UpdatedAt = DateTimeOffset.UtcNow;

            await _audit.WriteAsync(
                actorType: "User",
                actorId: currentUserId.ToString(),
                action: "RequisitionApproved",
                entityType: "PurchaseRequisition",
                entityId: requisition.Id.ToString(),
                branchId: requisition.BranchId.ToString(),
                detailsJson: JsonSerializer.Serialize(new
                {
                    requisitionNumber = requisition.RequisitionNumber,
                    finalStatus = requisition.Status,
                    approverId = currentUserId,
                    comment,
                }),
                ct);

            await _outbox.EnqueueAsync(
                eventType: "ApprovalDecided",
                payloadJson: JsonSerializer.Serialize(new
                {
                    requisitionId = requisition.Id,
                    documentType = "Requisition",
                    decision = "Approved",
                    approverId = currentUserId,
                    branchId = requisition.BranchId,
                }),
                version: 1,
                correlationId: _correlationIdProvider.GetCorrelationId(),
                causationId: null,
                branchId: requisition.BranchId.ToString(),
                ct);
        }
        else
        {
            throw new InvalidOperationException(
                "Only Submitted or Pending Approval requisitions can be approved (PRC-002).");
        }

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new InvalidOperationException(
                "Concurrent approval conflict: the requisition was modified by another request (PLT-032).");
        }

        await _idempotency.CompleteAsync(key, null, ct);

        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Rejects a Submitted (or PendingApproval) requisition (Submitted →
    /// Rejected, PRC-002). Same guards as approval: permission
    /// <c>perm:approval.approve</c> (PLT-034), branch access (BRN-011/012),
    /// and no self-approval (PLT-032). Writes an audit entry and enqueues an
    /// <c>ApprovalDecided</c> outbox event (ADR-007) atomically. Idempotent by
    /// <paramref name="idempotencyKey"/>; concurrent loser fails on rowversion.
    /// </summary>
    public async Task RejectRequisitionAsync(
        Guid requisitionId,
        string idempotencyKey,
        string comment,
        CancellationToken ct = default)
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
        string hash = ComputeDecisionHash("reject", requisitionId, comment);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException(
                    "Idempotency payload mismatch on requisition reject (IDEM-04).");

            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException(
                    "A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        PurchaseRequisition? requisition = await _db.PurchaseRequisitions
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(r => r.Id == requisitionId, ct);
        if (requisition is null)
        {
            throw new InvalidOperationException("Purchase requisition not found.");
        }

        Guid currentUserId = _currentUser.UserId ?? Guid.Empty;

        bool hasPermission = await _permissionResolver.HasPermissionAsync(
            currentUserId, PermissionCodes.ApprovalApprove, ct);
        if (!hasPermission)
        {
            throw new UnauthorizedAccessException(
                $"Missing required permission: {PermissionCodes.ApprovalApprove} (PLT-034).");
        }

        _branchGuard.RequireAccess(requisition.BranchId);

        if (requisition.Status is RequisitionStatus.Submitted or RequisitionStatus.PendingApproval)
        {
            // PLT-032: No self-approval — creator cannot reject their own document.
            if (requisition.CreatedByUserId.HasValue && requisition.CreatedByUserId.Value == currentUserId)
            {
                throw new UnauthorizedAccessException(
                    "Creator cannot reject their own requisition (PLT-032).");
            }

            requisition.Status = RequisitionStatus.Rejected;
            requisition.ApprovedByUserId = currentUserId;
            requisition.UpdatedAt = DateTimeOffset.UtcNow;

            await _audit.WriteAsync(
                actorType: "User",
                actorId: currentUserId.ToString(),
                action: "RequisitionRejected",
                entityType: "PurchaseRequisition",
                entityId: requisition.Id.ToString(),
                branchId: requisition.BranchId.ToString(),
                detailsJson: JsonSerializer.Serialize(new
                {
                    requisitionNumber = requisition.RequisitionNumber,
                    finalStatus = requisition.Status,
                    approverId = currentUserId,
                    comment,
                }),
                ct);

            await _outbox.EnqueueAsync(
                eventType: "ApprovalDecided",
                payloadJson: JsonSerializer.Serialize(new
                {
                    requisitionId = requisition.Id,
                    documentType = "Requisition",
                    decision = "Rejected",
                    approverId = currentUserId,
                    branchId = requisition.BranchId,
                }),
                version: 1,
                correlationId: _correlationIdProvider.GetCorrelationId(),
                causationId: null,
                branchId: requisition.BranchId.ToString(),
                ct);
        }
        else
        {
            throw new InvalidOperationException(
                "Only Submitted or Pending Approval requisitions can be rejected (PRC-002).");
        }

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new InvalidOperationException(
                "Concurrent rejection conflict: the requisition was modified by another request (PLT-032).");
        }

        await _idempotency.CompleteAsync(key, null, ct);

        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Returns a Submitted (or PendingApproval) requisition for changes
    /// (Submitted → Returned for Change, PRC-002). Same guards as approval:
    /// permission <c>perm:approval.approve</c> (PLT-034), branch access
    /// (BRN-011/012), and no self-approval (PLT-032). Writes an audit entry
    /// (audit-only, mirroring the established ReturnForChange pattern). Idempotent
    /// by <paramref name="idempotencyKey"/>; concurrent loser fails on rowversion.
    /// </summary>
    public async Task ReturnForChangeAsync(
        Guid requisitionId,
        string idempotencyKey,
        string comment,
        CancellationToken ct = default)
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
        string hash = ComputeDecisionHash("return-for-change", requisitionId, comment);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException(
                    "Idempotency payload mismatch on requisition return-for-change (IDEM-04).");

            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException(
                    "A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        PurchaseRequisition? requisition = await _db.PurchaseRequisitions
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(r => r.Id == requisitionId, ct);
        if (requisition is null)
        {
            throw new InvalidOperationException("Purchase requisition not found.");
        }

        Guid currentUserId = _currentUser.UserId ?? Guid.Empty;

        bool hasPermission = await _permissionResolver.HasPermissionAsync(
            currentUserId, PermissionCodes.ApprovalApprove, ct);
        if (!hasPermission)
        {
            throw new UnauthorizedAccessException(
                $"Missing required permission: {PermissionCodes.ApprovalApprove} (PLT-034).");
        }

        _branchGuard.RequireAccess(requisition.BranchId);

        if (requisition.Status is RequisitionStatus.Submitted or RequisitionStatus.PendingApproval)
        {
            // PLT-032: No self-approval — creator cannot return their own document.
            if (requisition.CreatedByUserId.HasValue && requisition.CreatedByUserId.Value == currentUserId)
            {
                throw new UnauthorizedAccessException(
                    "Creator cannot return their own requisition for change (PLT-032).");
            }

            requisition.Status = RequisitionStatus.ReturnedForChange;
            requisition.ApprovedByUserId = currentUserId;
            requisition.UpdatedAt = DateTimeOffset.UtcNow;

            await _audit.WriteAsync(
                actorType: "User",
                actorId: currentUserId.ToString(),
                action: "RequisitionReturnedForChange",
                entityType: "PurchaseRequisition",
                entityId: requisition.Id.ToString(),
                branchId: requisition.BranchId.ToString(),
                detailsJson: JsonSerializer.Serialize(new
                {
                    requisitionNumber = requisition.RequisitionNumber,
                    finalStatus = requisition.Status,
                    approverId = currentUserId,
                    comment,
                }),
                ct);
        }
        else
        {
            throw new InvalidOperationException(
                "Only Submitted or Pending Approval requisitions can be returned for change (PRC-002).");
        }

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new InvalidOperationException(
                "Concurrent return-for-change conflict: the requisition was modified by another request (PLT-032).");
        }

        await _idempotency.CompleteAsync(key, null, ct);

        await session.CommitAsync(ct);
    }

    private static void ValidateCommand(CreateRequisitionCommand command)
    {
        if (command.Lines is null || command.Lines.Count == 0)
        {
            throw new ArgumentException("At least one requisition line is required (PRC-001).", nameof(command));
        }

        int index = 0;
        foreach (RequisitionLineInput line in command.Lines)
        {
            if (line.ProductId == Guid.Empty)
            {
                throw new ArgumentException(
                    $"Requisition line {index} has an empty ProductId (PRC-001, DM-4).", nameof(command));
            }
            if (line.Qty <= 0m)
            {
                throw new ArgumentException(
                    $"Requisition line {index} quantity must be positive (PRC-001).", nameof(command));
            }
            if (string.IsNullOrWhiteSpace(line.Unit))
            {
                throw new ArgumentException(
                    $"Requisition line {index} unit is required (PRC-001).", nameof(command));
            }
            index++;
        }
    }

    private string BuildKey(string commandType, string idempotencyKey)
    {
        string userId = _currentUser.UserId?.ToString() ?? "anonymous";
        return $"requisition:{commandType}:{userId}:{idempotencyKey}";
    }

    /// <summary>
    /// Derives a stable requisition id from the idempotency key so a replay
    /// returns the same id without a second insert (IDEM-03). The key already
    /// encodes the command type, user and client key.
    /// </summary>
    private static Guid DeriveRequisitionId(string key)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return new Guid(hash.AsSpan(0, 16));
    }

    private static string ComputeCommandHash(CreateRequisitionCommand command)
    {
        var sb = new StringBuilder();
        sb.Append(command.DestinationWarehouseId).Append('|');
        sb.Append(command.Justification).Append('|');
        foreach (RequisitionLineInput line in command.Lines)
        {
            sb.Append(line.ProductId).Append(',')
              .Append(line.Qty).Append(',')
              .Append(line.Unit).Append(',')
              .Append(line.NeededBy?.ToString("O") ?? "").Append(';');
        }
        return Hash(sb.ToString());
    }

    private static string ComputeIdHash(Guid requisitionId) => Hash(requisitionId.ToString());

    /// <summary>
    /// Deterministic idempotency hash for a decision command, covering the
    /// command type, requisition id and comment so a replay with the same key
    /// and comment is a no-op while a different comment under the same key is a
    /// deterministic IDEM-04 payload mismatch.
    /// </summary>
    private static string ComputeDecisionHash(string commandType, Guid requisitionId, string comment)
    {
        return Hash($"{commandType}:{requisitionId}:{comment}");
    }

    private static string Hash(string input)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(input);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}

/// <summary>
/// Command to create a Draft purchase requisition (PRC-001).
/// </summary>
public sealed record CreateRequisitionCommand(
    Guid DestinationWarehouseId,
    string Justification,
    IReadOnlyList<RequisitionLineInput> Lines);

/// <summary>
/// A single requisition line input (PRC-001). Qty must be positive; ProductId
/// is identifier-validated only (DM-4).
/// </summary>
public sealed record RequisitionLineInput(
    Guid ProductId,
    decimal Qty,
    string Unit,
    DateTimeOffset? NeededBy);