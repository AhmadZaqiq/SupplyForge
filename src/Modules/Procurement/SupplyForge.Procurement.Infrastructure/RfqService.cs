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
/// Domain service for Request for Quotation lifecycle (PRC-020, PRC-021, PRC-023).
/// Creates an RFQ from an approved requisition or directly, sends it to one or
/// more suppliers with a deadline, and records quotes. No HTTP endpoints —
/// permission-gated (B-12) so callers invoke via domain service directly.
/// <para>
/// Every command runs inside one ambient transaction (ADR-003, MOD-TXN-01):
/// the procurement mutation, the idempotency claim, the document sequence
/// allocation, the outbox enqueue and the audit write all commit or roll back
/// together.
/// </para>
/// </summary>
public sealed class RfqService
{
    private const string SequenceScope = "procurement";
    private const string SequencePrefix = "RFQ";
    private const int SequencePadWidth = 6;

    private readonly ProcurementDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly ICorrelationIdProvider _correlationIdProvider;
    private readonly IIdempotencyStore _idempotency;
    private readonly IOutbox _outbox;
    private readonly IDocumentSequenceService _sequences;
    private readonly IWarehouseBranchResolver _warehouseBranchResolver;
    private readonly IBranchGuard _branchGuard;
    private readonly IAuditWriter _audit;
    private readonly IDbSessionFactory _sessionFactory;

    public RfqService(
        ProcurementDbContext db,
        ICurrentUser currentUser,
        ICorrelationIdProvider correlationIdProvider,
        IIdempotencyStore idempotency,
        IOutbox outbox,
        IDocumentSequenceService sequences,
        IWarehouseBranchResolver warehouseBranchResolver,
        IBranchGuard branchGuard,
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
        _audit = audit;
        _sessionFactory = sessionFactory;
    }

    /// <summary>
    /// Creates a Draft RFQ (PRC-020). From an approved requisition or directly
    /// (PRC-023 skip-RFQ rule: below-amount or rule-allowed direct PO bypasses
    /// RFQ — the caller decides whether to create an RFQ or a PO directly).
    /// Idempotent by <paramref name="idempotencyKey"/>.
    /// </summary>
    public async Task<Guid> CreateRfqAsync(
        CreateRfqCommand command,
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
        Guid rfqId = DeriveRfqId(key);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                bool exists = await _db.Rfqs.AnyAsync(r => r.Id == rfqId, ct);
                if (!exists)
                {
                    throw new InvalidOperationException("Idempotency replay found no RFQ for the completed key (IDEM-03).");
                }
                await session.CommitAsync(ct);
                return rfqId;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on RFQ create (IDEM-04).");

            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        var rfq = new Rfq
        {
            Id = rfqId,
            RfqNumber = null,
            BranchId = branchId.Value,
            Status = RfqStatus.Draft,
            SourceRequisitionId = command.SourceRequisitionId,
            Deadline = command.Deadline,
            Justification = command.Justification,
            DestinationWarehouseId = command.DestinationWarehouseId,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        foreach (RfqLineInput line in command.Lines)
        {
            rfq.Lines.Add(new RfqLine
            {
                Id = Guid.NewGuid(),
                RfqId = rfq.Id,
                ProductId = line.ProductId,
                Qty = line.Qty,
                Unit = line.Unit,
                NeededBy = line.NeededBy,
            });
        }

        _db.Rfqs.Add(rfq);
        await _db.SaveChangesAsync(ct);

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "RfqCreated",
            entityType: "Rfq",
            entityId: rfq.Id.ToString(),
            branchId: rfq.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
        return rfq.Id;
    }

    /// <summary>
    /// Sends a Draft RFQ (Draft → Sent): allocates the document number
    /// (PRC-021), enqueues a <c>RfqSent</c> outbox event (MOD-3, OUT-01).
    /// Idempotent by <paramref name="idempotencyKey"/>.
    /// </summary>
    public async Task SendRfqAsync(
        Guid rfqId,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("send", idempotencyKey);
        string hash = ComputeIdHash(rfqId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on RFQ send (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        Rfq? rfq = await _db.Rfqs
            .IgnoreQueryFilters()
            .Include(r => r.Lines)
            .FirstOrDefaultAsync(r => r.Id == rfqId, ct);
        if (rfq is null)
        {
            throw new InvalidOperationException("RFQ not found.");
        }

        _branchGuard.RequireAccess(rfq.BranchId);

        if (rfq.Status != RfqStatus.Draft)
        {
            throw new InvalidOperationException("Only Draft RFQs can be sent (PRC-021).");
        }

        string number = await _sequences.NextAsync(SequenceScope, SequencePrefix, SequencePadWidth, ct);
        DateTimeOffset sentAt = DateTimeOffset.UtcNow;

        rfq.RfqNumber = number;
        rfq.Status = RfqStatus.Sent;
        rfq.UpdatedAt = sentAt;

        string payload = JsonSerializer.Serialize(new
        {
            rfqId = rfq.Id,
            rfqNumber = number,
            branchId = rfq.BranchId,
            deadline = rfq.Deadline,
            sentAt,
            sentBy = _currentUser.UserId?.ToString() ?? string.Empty,
        });

        await _outbox.EnqueueAsync(
            eventType: "RfqSent",
            payloadJson: payload,
            version: 1,
            correlationId: _correlationIdProvider.GetCorrelationId(),
            causationId: null,
            branchId: rfq.BranchId.ToString(),
            ct);

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "RfqSent",
            entityType: "Rfq",
            entityId: rfq.Id.ToString(),
            branchId: rfq.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _db.SaveChangesAsync(ct);
        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Cancels a Draft RFQ (Draft → Cancelled). Audit-only.
    /// </summary>
    public async Task CancelRfqAsync(
        Guid rfqId,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("cancel", idempotencyKey);
        string hash = ComputeIdHash(rfqId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on RFQ cancel (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        Rfq? rfq = await _db.Rfqs.IgnoreQueryFilters().FirstOrDefaultAsync(r => r.Id == rfqId, ct);
        if (rfq is null)
        {
            throw new InvalidOperationException("RFQ not found.");
        }

        _branchGuard.RequireAccess(rfq.BranchId);

        if (rfq.Status != RfqStatus.Draft)
        {
            throw new InvalidOperationException("Only Draft RFQs can be cancelled (PRC-021).");
        }

        rfq.Status = RfqStatus.Cancelled;
        rfq.UpdatedAt = DateTimeOffset.UtcNow;

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "RfqCancelled",
            entityType: "Rfq",
            entityId: rfq.Id.ToString(),
            branchId: rfq.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _db.SaveChangesAsync(ct);
        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    private static void ValidateCommand(CreateRfqCommand command)
    {
        if (command.Lines is null || command.Lines.Count == 0)
        {
            throw new ArgumentException("At least one RFQ line is required (PRC-020).", nameof(command));
        }

        int index = 0;
        foreach (RfqLineInput line in command.Lines)
        {
            if (line.ProductId == Guid.Empty)
            {
                throw new ArgumentException(
                    $"RFQ line {index} has an empty ProductId (PRC-020, DM-4).", nameof(command));
            }
            if (line.Qty <= 0m)
            {
                throw new ArgumentException(
                    $"RFQ line {index} quantity must be positive (PRC-020).", nameof(command));
            }
            if (string.IsNullOrWhiteSpace(line.Unit))
            {
                throw new ArgumentException(
                    $"RFQ line {index} unit is required (PRC-020).", nameof(command));
            }
            index++;
        }

        if (command.Deadline <= DateTimeOffset.UtcNow)
        {
            throw new ArgumentException("RFQ deadline must be in the future (PRC-020).", nameof(command));
        }
    }

    private string BuildKey(string commandType, string idempotencyKey)
    {
        string userId = _currentUser.UserId?.ToString() ?? "anonymous";
        return $"rfq:{commandType}:{userId}:{idempotencyKey}";
    }

    private static Guid DeriveRfqId(string key)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return new Guid(hash.AsSpan(0, 16));
    }

    private static string ComputeCommandHash(CreateRfqCommand command)
    {
        var sb = new StringBuilder();
        sb.Append(command.DestinationWarehouseId).Append('|');
        sb.Append(command.SourceRequisitionId?.ToString() ?? "null").Append('|');
        sb.Append(command.Deadline.ToString("O")).Append('|');
        sb.Append(command.Justification).Append('|');
        foreach (RfqLineInput line in command.Lines)
        {
            sb.Append(line.ProductId).Append(',')
              .Append(line.Qty).Append(',')
              .Append(line.Unit).Append(',')
              .Append(line.NeededBy?.ToString("O") ?? "").Append(';');
        }
        return Hash(sb.ToString());
    }

    private static string ComputeIdHash(Guid rfqId) => Hash(rfqId.ToString());

    private static string Hash(string input)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(input);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}

/// <summary>
/// Command to create a Draft RFQ (PRC-020).
/// </summary>
public sealed record CreateRfqCommand(
    Guid DestinationWarehouseId,
    Guid? SourceRequisitionId,
    DateTimeOffset Deadline,
    string Justification,
    IReadOnlyList<RfqLineInput> Lines);

/// <summary>
/// A single RFQ line input (PRC-020).
/// </summary>
public sealed record RfqLineInput(
    Guid ProductId,
    decimal Qty,
    string Unit,
    DateTimeOffset? NeededBy);
