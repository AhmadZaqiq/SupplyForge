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
/// Domain service for Purchase Order lifecycle (PRC-050, PRC-051, PRC-052,
/// PRC-053, PRC-054): create a PO from an awarded quote, approved requisition,
/// or direct (permission-gated); send; cancel; receive; revise. Approval
/// transitions (PendingApproval → Approved/Rejected) are blocked on ADR-007
/// (PRC-003).
/// <para>
/// Every command runs inside one ambient transaction (ADR-003, MOD-TXN-01).
/// </para>
/// </summary>
public sealed class PurchaseOrderService
{
    private const string SequenceScope = "procurement";
    private const string SequencePrefix = "PO";
    private const int SequencePadWidth = 6;

    /// <summary>
    /// Maximum total amount for a direct PO (Source = "direct") that skips
    /// the RFQ process (PRC-023). Above this threshold, the RFQ → Quote →
    /// Award flow is required. May need owner confirmation.
    /// </summary>
    private const decimal DirectPoMaxAmount = 5000.00m;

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

    public PurchaseOrderService(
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
    /// Creates a Draft Purchase Order (PRC-050). From an awarded quote,
    /// approved requisition, or directly (permission-gated — B-12).
    /// Idempotent by <paramref name="idempotencyKey"/>.
    /// </summary>
    public async Task<Guid> CreatePurchaseOrderAsync(
        CreatePurchaseOrderCommand command,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        ValidateCommand(command);

        // PRC-023: direct PO below threshold skips RFQ; above threshold requires RFQ flow
        if (command.Source == "direct")
        {
            decimal totalAmount = command.Lines.Sum(l => l.OrderedQty * l.Price + l.Tax);
            if (totalAmount > DirectPoMaxAmount)
            {
                throw new InvalidOperationException(
                    $"Direct PO total {totalAmount:C} exceeds direct PO limit {DirectPoMaxAmount:C} (PRC-023). Use RFQ → Quote → Award flow instead.");
            }
        }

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
        Guid poId = DerivePoId(key);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                bool exists = await _db.PurchaseOrders.AnyAsync(p => p.Id == poId, ct);
                if (!exists)
                {
                    throw new InvalidOperationException("Idempotency replay found no PO for the completed key (IDEM-03).");
                }
                await session.CommitAsync(ct);
                return poId;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on PO create (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        var po = new PurchaseOrder
        {
            Id = poId,
            PoNumber = null,
            BranchId = branchId.Value,
            Status = PurchaseOrderStatus.Draft,
            Source = command.Source,
            SourceDocumentId = command.SourceDocumentId,
            SupplierId = command.SupplierId,
            ExpectedDate = command.ExpectedDate,
            Justification = command.Justification,
            DestinationWarehouseId = command.DestinationWarehouseId,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        foreach (PurchaseOrderLineInput line in command.Lines)
        {
            po.Lines.Add(new PurchaseOrderLine
            {
                Id = Guid.NewGuid(),
                PurchaseOrderId = po.Id,
                ProductId = line.ProductId,
                OrderedQty = line.OrderedQty,
                Unit = line.Unit,
                Price = line.Price,
                Tax = line.Tax,
                ExpectedDate = line.ExpectedDate,
                DestinationWarehouseId = command.DestinationWarehouseId,
            });
        }

        _db.PurchaseOrders.Add(po);
        await _db.SaveChangesAsync(ct);

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "PurchaseOrderCreated",
            entityType: "PurchaseOrder",
            entityId: po.Id.ToString(),
            branchId: po.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
        return po.Id;
    }

    /// <summary>
    /// Sends a Draft/PendingApproval PO (Draft → Sent): allocates the document
    /// number (PRC-052), records sent time, enqueues a <c>PurchaseOrderSent</c>
    /// outbox event. Idempotent by <paramref name="idempotencyKey"/>.
    /// </summary>
    public async Task SendPurchaseOrderAsync(
        Guid poId,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("send", idempotencyKey);
        string hash = ComputeIdHash(poId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on PO send (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        PurchaseOrder? po = await _db.PurchaseOrders
            .IgnoreQueryFilters()
            .Include(p => p.Lines)
            .FirstOrDefaultAsync(p => p.Id == poId, ct);
        if (po is null)
        {
            throw new InvalidOperationException("Purchase order not found.");
        }

        _branchGuard.RequireAccess(po.BranchId);

        if (po.Status != PurchaseOrderStatus.Draft && po.Status != PurchaseOrderStatus.PendingApproval)
        {
            throw new InvalidOperationException("Only Draft or PendingApproval POs can be sent (PRC-052).");
        }

        string number = await _sequences.NextAsync(SequenceScope, SequencePrefix, SequencePadWidth, ct);
        DateTimeOffset sentAt = DateTimeOffset.UtcNow;

        po.PoNumber = number;
        po.Status = PurchaseOrderStatus.Sent;
        po.SentAt = sentAt;
        po.UpdatedAt = sentAt;

        string payload = JsonSerializer.Serialize(new
        {
            poId = po.Id,
            poNumber = number,
            branchId = po.BranchId,
            supplierId = po.SupplierId,
            expectedDate = po.ExpectedDate,
            sentAt,
            sentBy = _currentUser.UserId?.ToString() ?? string.Empty,
            lines = po.Lines
                .Select(l => new
                {
                    productId = l.ProductId,
                    destinationWarehouseId = l.DestinationWarehouseId,
                    orderedQty = l.OrderedQty,
                    receivedQty = l.ReceivedQty,
                    unitPrice = l.Price,
                })
                .ToList(),
        });

        await _outbox.EnqueueAsync(
            eventType: "PurchaseOrderSent",
            payloadJson: payload,
            version: 1,
            correlationId: _correlationIdProvider.GetCorrelationId(),
            causationId: null,
            branchId: po.BranchId.ToString(),
            ct);

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "PurchaseOrderSent",
            entityType: "PurchaseOrder",
            entityId: po.Id.ToString(),
            branchId: po.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _db.SaveChangesAsync(ct);
        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Cancels a Draft PO (Draft → Cancelled). Only allowed if nothing has
    /// been received (PRC-054). After partial receipt, close the unreceived
    /// remainder instead.
    /// </summary>
    public async Task CancelPurchaseOrderAsync(
        Guid poId,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("cancel", idempotencyKey);
        string hash = ComputeIdHash(poId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on PO cancel (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        PurchaseOrder? po = await _db.PurchaseOrders
            .IgnoreQueryFilters()
            .Include(p => p.Lines)
            .FirstOrDefaultAsync(p => p.Id == poId, ct);
        if (po is null)
        {
            throw new InvalidOperationException("Purchase order not found.");
        }

        _branchGuard.RequireAccess(po.BranchId);

        if (po.Status != PurchaseOrderStatus.Draft)
        {
            throw new InvalidOperationException("Only Draft POs can be cancelled (PRC-054).");
        }

        // PRC-054: cancel only if nothing received
        if (po.Lines.Any(l => l.ReceivedQty > 0))
        {
            throw new InvalidOperationException(
                "Cannot cancel a PO with received quantities — close the unreceived remainder instead (PRC-054).");
        }

        po.Status = PurchaseOrderStatus.Cancelled;
        po.UpdatedAt = DateTimeOffset.UtcNow;

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "PurchaseOrderCancelled",
            entityType: "PurchaseOrder",
            entityId: po.Id.ToString(),
            branchId: po.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _outbox.EnqueueAsync(
            eventType: "PurchaseOrderCancelled",
            payloadJson: JsonSerializer.Serialize(new
            {
                poId = po.Id,
                branchId = po.BranchId,
            }),
            version: 1,
            correlationId: _correlationIdProvider.GetCorrelationId(),
            causationId: null,
            branchId: po.BranchId.ToString(),
            ct);

        await _db.SaveChangesAsync(ct);
        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Receives goods against PO lines (PRC-055): updates received qty per
    /// line, transitions PO status to PartiallyReceived/Received. Over-receipt
    /// beyond ordered+tolerance is blocked unless authorized override (PRC-056).
    /// </summary>
    public async Task ReceivePurchaseOrderAsync(
        ReceivePurchaseOrderCommand command,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        ValidateCommand(command);

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("receive", idempotencyKey);
        string hash = ComputeCommandHash(command);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on PO receive (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        PurchaseOrder? po = await _db.PurchaseOrders
            .IgnoreQueryFilters()
            .Include(p => p.Lines)
            .FirstOrDefaultAsync(p => p.Id == command.PurchaseOrderId, ct);
        if (po is null)
        {
            throw new InvalidOperationException("Purchase order not found.");
        }

        _branchGuard.RequireAccess(po.BranchId);

        if (po.Status == PurchaseOrderStatus.Cancelled || po.Status == PurchaseOrderStatus.Closed || po.Status == PurchaseOrderStatus.Rejected)
        {
            throw new InvalidOperationException("Cannot receive on a Cancelled/Closed/Rejected PO (PRC business rules).");
        }

        foreach (ReceiveLineInput line in command.Lines)
        {
            PurchaseOrderLine? poLine = po.Lines.FirstOrDefault(l => l.ProductId == line.ProductId);
            if (poLine is null)
            {
                throw new InvalidOperationException(
                    $"Product {line.ProductId} not on PO {po.Id} (PRC-055).");
            }

            decimal newReceived = poLine.ReceivedQty + line.ReceivedQty;
            decimal tolerance = command.OverReceiptTolerancePercent ?? 0m;
            decimal maxAllowed = poLine.OrderedQty * (1m + tolerance / 100m);

            if (newReceived > maxAllowed && !command.AuthorizedOverride)
            {
                throw new InvalidOperationException(
                    $"Over-receipt beyond tolerance {tolerance}% for product {line.ProductId} (PRC-056).");
            }

            poLine.ReceivedQty = newReceived;
            if (line.RejectedQty.HasValue)
            {
                poLine.RejectedQty = line.RejectedQty.Value;
            }
        }

        // Update PO status based on receipt (PRC-051)
        bool allReceived = po.Lines.All(l => l.ReceivedQty >= l.OrderedQty);
        bool anyReceived = po.Lines.Any(l => l.ReceivedQty > 0);

        if (allReceived)
        {
            po.Status = PurchaseOrderStatus.Received;
        }
        else if (anyReceived)
        {
            po.Status = PurchaseOrderStatus.PartiallyReceived;
        }

        po.UpdatedAt = DateTimeOffset.UtcNow;

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "PurchaseOrderReceived",
            entityType: "PurchaseOrder",
            entityId: po.Id.ToString(),
            branchId: po.BranchId.ToString(),
            detailsJson: JsonSerializer.Serialize(new
            {
                receivedLines = command.Lines.Select(l => new { l.ProductId, l.ReceivedQty, l.RejectedQty }),
            }),
            ct);

        await _db.SaveChangesAsync(ct);
        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Revises the expected delivery date on a PO (PRC-057). Records the old
    /// and new dates in expected date history. Increments RevisionNumber if the
    /// PO has already been sent (PRC-053 numbered revision). Idempotent by
    /// <paramref name="idempotencyKey"/>.
    /// <para>
    /// Re-approval on value increase over threshold is blocked on PRC-003 /
    /// ADR-007 and is not implemented here.
    /// </para>
    /// </summary>
    public async Task ReviseExpectedDateAsync(
        ReviseExpectedDateCommand command,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        ValidateCommand(command);

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("revise-expected-date", idempotencyKey);
        string hash = ComputeReviseCommandHash(command);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on PO expected date revise (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        PurchaseOrder? po = await _db.PurchaseOrders
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(p => p.Id == command.PurchaseOrderId, ct);
        if (po is null)
        {
            throw new InvalidOperationException("Purchase order not found.");
        }

        _branchGuard.RequireAccess(po.BranchId);

        if (po.Status == PurchaseOrderStatus.Cancelled || po.Status == PurchaseOrderStatus.Closed || po.Status == PurchaseOrderStatus.Rejected)
        {
            throw new InvalidOperationException("Cannot revise expected date on a Cancelled/Closed/Rejected PO (PRC-057).");
        }

        if (po.ExpectedDate == command.NewExpectedDate)
        {
            // No change — idempotent no-op.
            await _idempotency.CompleteAsync(key, null, ct);
            await session.CommitAsync(ct);
            return;
        }

        // Record expected date history (PRC-057)
        _db.PurchaseOrderExpectedDateHistories.Add(new PurchaseOrderExpectedDateHistory
        {
            Id = Guid.NewGuid(),
            PurchaseOrderId = po.Id,
            OldExpectedDate = po.ExpectedDate,
            NewExpectedDate = command.NewExpectedDate,
            Reason = command.Reason,
            ChangedAt = DateTimeOffset.UtcNow,
            ChangedByUserId = _currentUser.UserId,
        });

        po.ExpectedDate = command.NewExpectedDate;
        po.UpdatedAt = DateTimeOffset.UtcNow;

        // PRC-053: numbered revision on change after send
        if (po.SentAt.HasValue || po.RevisionNumber > 0)
        {
            po.RevisionNumber++;
        }

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "PurchaseOrderExpectedDateRevised",
            entityType: "PurchaseOrder",
            entityId: po.Id.ToString(),
            branchId: po.BranchId.ToString(),
            detailsJson: JsonSerializer.Serialize(new
            {
                oldExpectedDate = po.ExpectedDate,
                newExpectedDate = command.NewExpectedDate,
                reason = command.Reason,
                revisionNumber = po.RevisionNumber,
            }),
            ct);

        await _outbox.EnqueueAsync(
            eventType: "PurchaseOrderExpectedDateRevised",
            payloadJson: JsonSerializer.Serialize(new
            {
                poId = po.Id,
                branchId = po.BranchId,
                newExpectedDate = command.NewExpectedDate,
            }),
            version: 1,
            correlationId: _correlationIdProvider.GetCorrelationId(),
            causationId: null,
            branchId: po.BranchId.ToString(),
            ct);

        await _db.SaveChangesAsync(ct);
        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    private static void ValidateCommand(CreatePurchaseOrderCommand command)
    {
        if (command.Lines is null || command.Lines.Count == 0)
        {
            throw new ArgumentException("At least one PO line is required (PRC-050).", nameof(command));
        }
        if (command.SupplierId == Guid.Empty)
        {
            throw new ArgumentException("Supplier id is required (PRC-050).", nameof(command));
        }
        if (command.ExpectedDate <= DateTimeOffset.UtcNow)
        {
            throw new ArgumentException("Expected date must be in the future (PRC-050).", nameof(command));
        }

        int index = 0;
        foreach (PurchaseOrderLineInput line in command.Lines)
        {
            if (line.ProductId == Guid.Empty)
            {
                throw new ArgumentException(
                    $"PO line {index} has an empty ProductId (PRC-050, DM-4).", nameof(command));
            }
            if (line.OrderedQty <= 0m)
            {
                throw new ArgumentException(
                    $"PO line {index} quantity must be positive (PRC-050).", nameof(command));
            }
            if (string.IsNullOrWhiteSpace(line.Unit))
            {
                throw new ArgumentException(
                    $"PO line {index} unit is required (PRC-050).", nameof(command));
            }
            index++;
        }
    }

    private static void ValidateCommand(ReceivePurchaseOrderCommand command)
    {
        if (command.PurchaseOrderId == Guid.Empty)
        {
            throw new ArgumentException("PO id is required (PRC-055).", nameof(command));
        }
        if (command.Lines is null || command.Lines.Count == 0)
        {
            throw new ArgumentException("At least one receive line is required (PRC-055).", nameof(command));
        }
    }

    private static void ValidateCommand(ReviseExpectedDateCommand command)
    {
        if (command.PurchaseOrderId == Guid.Empty)
        {
            throw new ArgumentException("PO id is required (PRC-057).", nameof(command));
        }
        if (command.NewExpectedDate <= DateTimeOffset.UtcNow)
        {
            throw new ArgumentException("New expected date must be in the future (PRC-057).", nameof(command));
        }
        if (string.IsNullOrWhiteSpace(command.Reason))
        {
            throw new ArgumentException("Reason is required when revising expected date (PRC-057).", nameof(command));
        }
    }

    private string BuildKey(string commandType, string idempotencyKey)
    {
        string userId = _currentUser.UserId?.ToString() ?? "anonymous";
        return $"purchaseorder:{commandType}:{userId}:{idempotencyKey}";
    }

    private static Guid DerivePoId(string key)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return new Guid(hash.AsSpan(0, 16));
    }

    private static string ComputeCommandHash(CreatePurchaseOrderCommand command)
    {
        var sb = new StringBuilder();
        sb.Append(command.DestinationWarehouseId).Append('|');
        sb.Append(command.Source).Append('|');
        sb.Append(command.SourceDocumentId?.ToString() ?? "null").Append('|');
        sb.Append(command.SupplierId).Append('|');
        sb.Append(command.ExpectedDate.ToString("O")).Append('|');
        sb.Append(command.Justification).Append('|');
        foreach (PurchaseOrderLineInput line in command.Lines)
        {
            sb.Append(line.ProductId).Append(',')
              .Append(line.OrderedQty).Append(',')
              .Append(line.Unit).Append(',')
              .Append(line.Price).Append(',')
              .Append(line.Tax).Append(',')
              .Append(line.ExpectedDate.ToString("O")).Append(';');
        }
        return Hash(sb.ToString());
    }

    private static string ComputeCommandHash(ReceivePurchaseOrderCommand command)
    {
        var sb = new StringBuilder();
        sb.Append(command.PurchaseOrderId).Append('|');
        sb.Append(command.OverReceiptTolerancePercent ?? 0m).Append('|');
        sb.Append(command.AuthorizedOverride).Append('|');
        foreach (ReceiveLineInput line in command.Lines.OrderBy(l => l.ProductId))
        {
            sb.Append(line.ProductId).Append(',')
              .Append(line.ReceivedQty).Append(',')
              .Append(line.RejectedQty ?? 0m).Append(';');
        }
        return Hash(sb.ToString());
    }

    private static string ComputeIdHash(Guid poId) => Hash(poId.ToString());

    private static string ComputeReviseCommandHash(ReviseExpectedDateCommand command)
    {
        var sb = new StringBuilder();
        sb.Append(command.PurchaseOrderId).Append('|');
        sb.Append(command.NewExpectedDate.ToString("O")).Append('|');
        sb.Append(command.Reason ?? "");
        return Hash(sb.ToString());
    }

    private static string Hash(string input)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(input);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}

/// <summary>
/// Command to create a Draft Purchase Order (PRC-050).
/// </summary>
public sealed record CreatePurchaseOrderCommand(
    Guid DestinationWarehouseId,
    string Source,
    Guid? SourceDocumentId,
    Guid SupplierId,
    DateTimeOffset ExpectedDate,
    string Justification,
    IReadOnlyList<PurchaseOrderLineInput> Lines);

/// <summary>
/// A single PO line input (PRC-050).
/// </summary>
public sealed record PurchaseOrderLineInput(
    Guid ProductId,
    decimal OrderedQty,
    string Unit,
    decimal Price,
    decimal Tax,
    DateTimeOffset ExpectedDate);

/// <summary>
/// Command to receive goods against PO lines (PRC-055, PRC-056).
/// </summary>
public sealed record ReceivePurchaseOrderCommand(
    Guid PurchaseOrderId,
    IReadOnlyList<ReceiveLineInput> Lines,
    decimal? OverReceiptTolerancePercent,
    bool AuthorizedOverride);

/// <summary>
/// A single receive line input (PRC-055).
/// </summary>
public sealed record ReceiveLineInput(
    Guid ProductId,
    decimal ReceivedQty,
    decimal? RejectedQty);

/// <summary>
/// Command to revise the expected delivery date on a PO (PRC-057).
/// </summary>
public sealed record ReviseExpectedDateCommand(
    Guid PurchaseOrderId,
    DateTimeOffset NewExpectedDate,
    string Reason);
