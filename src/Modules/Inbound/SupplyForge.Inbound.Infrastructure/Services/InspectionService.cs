using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Inbound.Domain;
using SupplyForge.Inbound.Infrastructure.Data;
using SupplyForge.MasterData.Contracts.Product;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Outbox;

namespace SupplyForge.Inbound.Infrastructure.Services;

/// <summary>
/// Domain service for inspection sessions (INB-030 through INB-038).
/// Manages partial/full inspection of goods receipt lines, enforces quantity
/// invariants (INB-035, INB-036), transitions GR status (INB-038), and
/// publishes <c>InspectionCompleted</c> outbox events (INB-034).
/// </summary>
public sealed class InspectionService
{
    private const string SequenceScope = "inbound";
    private const string SequencePrefix = "INSP";
    private const int SequencePadWidth = 6;

    private readonly InboundDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly ICorrelationIdProvider _correlationIdProvider;
    private readonly IIdempotencyStore _idempotency;
    private readonly IOutbox _outbox;
    private readonly IDbSessionFactory _sessionFactory;
    private readonly IBranchGuard _branchGuard;
    private readonly IAuditWriter _audit;
    private readonly IProductQuery _productQuery;

    public InspectionService(
        InboundDbContext db,
        ICurrentUser currentUser,
        ICorrelationIdProvider correlationIdProvider,
        IIdempotencyStore idempotency,
        IOutbox outbox,
        IDbSessionFactory sessionFactory,
        IBranchGuard branchGuard,
        IAuditWriter audit,
        IProductQuery productQuery)
    {
        _db = db;
        _currentUser = currentUser;
        _correlationIdProvider = correlationIdProvider;
        _idempotency = idempotency;
        _outbox = outbox;
        _sessionFactory = sessionFactory;
        _branchGuard = branchGuard;
        _audit = audit;
        _productQuery = productQuery;
    }

    /// <summary>
    /// Starts an inspection session against a goods receipt (INB-032).
    /// The GR must be in <c>Under Inspection</c> status. Idempotent by
    /// <paramref name="idempotencyKey"/>.
    /// </summary>
    public async Task<Guid> StartInspectionSessionAsync(
        Guid goodsReceiptId,
        Guid inspectorId,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        await using IDbSession dbSession = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("start", idempotencyKey);
        string hash = ComputeIdHash(goodsReceiptId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                bool exists = await _db.InspectionSessions.AnyAsync(s => s.GoodsReceiptId == goodsReceiptId, ct);
                if (!exists)
                {
                    throw new InvalidOperationException("Idempotency replay found no inspection session for the completed key (IDEM-03).");
                }
                await dbSession.CommitAsync(ct);
                InspectionSession? existing = await _db.InspectionSessions
                    .FirstOrDefaultAsync(s => s.GoodsReceiptId == goodsReceiptId, ct);
                return existing!.Id;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on inspection session start (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        GoodsReceipt? gr = await _db.GoodsReceipts
            .Include(g => g.Lines)
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(g => g.Id == goodsReceiptId, ct);
        if (gr is null)
        {
            throw new InvalidOperationException("Goods receipt not found.");
        }

        _branchGuard.RequireAccess(gr.BranchId);

        if (gr.Status != GoodsReceiptStatus.UnderInspection)
        {
            throw new InvalidOperationException(
                "Only goods receipts in Under Inspection status can start an inspection session (INB-038).");
        }

        var inspSession = new InspectionSession
        {
            Id = Guid.NewGuid(),
            GoodsReceiptId = gr.Id,
            InspectorId = inspectorId,
            StartedAt = DateTimeOffset.UtcNow,
            Status = "InProgress",
        };

        _db.InspectionSessions.Add(inspSession);
        await _db.SaveChangesAsync(ct);

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "InspectionSessionStarted",
            entityType: "InspectionSession",
            entityId: inspSession.Id.ToString(),
            branchId: gr.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await dbSession.CommitAsync(ct);
        return inspSession.Id;
    }

    /// <summary>
    /// Records an inspection result for one goods receipt line (INB-032, INB-035, INB-036).
    /// Validates that accepted + rejected does not exceed PendingQty.
    /// </summary>
    public async Task RecordInspectionResultAsync(
        Guid sessionId,
        Guid goodsReceiptLineId,
        decimal acceptedQty,
        decimal rejectedQty,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        if (acceptedQty < 0m)
        {
            throw new ArgumentException("Accepted quantity cannot be negative (INB-035).", nameof(acceptedQty));
        }
        if (rejectedQty < 0m)
        {
            throw new ArgumentException("Rejected quantity cannot be negative (INB-035).", nameof(rejectedQty));
        }

        await using IDbSession dbSession = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("record", idempotencyKey);
        string hash = ComputeCommandHash(sessionId, goodsReceiptLineId, acceptedQty, rejectedQty);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await dbSession.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on inspection record (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        InspectionSession? inspSession = await _db.InspectionSessions
            .Include(s => s.Lines)
            .FirstOrDefaultAsync(s => s.Id == sessionId, ct);
        if (inspSession is null)
        {
            throw new InvalidOperationException("Inspection session not found.");
        }
        if (inspSession.Status != "InProgress")
        {
            throw new InvalidOperationException("Only InProgress inspection sessions can record results (INB-032).");
        }

        GoodsReceipt? gr = await _db.GoodsReceipts
            .Include(g => g.Lines)
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(g => g.Id == inspSession.GoodsReceiptId, ct);
        if (gr is null)
        {
            throw new InvalidOperationException("Goods receipt not found.");
        }

        _branchGuard.RequireAccess(gr.BranchId);

        GoodsReceiptLine? line = gr.Lines.FirstOrDefault(l => l.Id == goodsReceiptLineId);
        if (line is null)
        {
            throw new InvalidOperationException("Goods receipt line not found on this goods receipt.");
        }

        // INB-036: session shall post no more than PendingQty.
        decimal pendingQty = line.ReceivedQty - line.InspectedQty;
        if (acceptedQty + rejectedQty > pendingQty)
        {
            throw new InvalidOperationException(
                $"Inspection quantity {acceptedQty + rejectedQty} exceeds PendingQty {pendingQty} for line {goodsReceiptLineId} (INB-036).");
        }

        var inspLine = new InspectionLine
        {
            Id = Guid.NewGuid(),
            InspectionSessionId = sessionId,
            GoodsReceiptLineId = line.Id,
            ProductId = line.ProductId,
            AcceptedQtyDelta = acceptedQty,
            RejectedQtyDelta = rejectedQty,
            InspectedAt = DateTimeOffset.UtcNow,
        };

        // INB-035: update cumulative inspected/accepted/rejected on the GR line.
        line.InspectedQty += acceptedQty + rejectedQty;
        line.AcceptedQty += acceptedQty;
        line.RejectedQty += rejectedQty;

        _db.InspectionLines.Add(inspLine);
        await _db.SaveChangesAsync(ct);

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "InspectionResultRecorded",
            entityType: "InspectionLine",
            entityId: inspLine.Id.ToString(),
            branchId: gr.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await dbSession.CommitAsync(ct);
    }

    /// <summary>
    /// Completes an inspection session (INB-034). Marks the session Completed,
    /// transitions the GR to <c>Completed</c> when all inspection-required lines
    /// have <c>PendingQty = 0</c> (INB-038), and publishes <c>InspectionCompleted</c>
    /// outbox event with an explicit <c>IsFinal</c> flag.
    /// </summary>
    public async Task CompleteInspectionSessionAsync(
        Guid sessionId,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        await using IDbSession dbSession = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("complete", idempotencyKey);
        string hash = ComputeIdHash(sessionId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await dbSession.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on inspection session complete (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        InspectionSession? inspSession = await _db.InspectionSessions
            .Include(s => s.Lines)
            .FirstOrDefaultAsync(s => s.Id == sessionId, ct);
        if (inspSession is null)
        {
            throw new InvalidOperationException("Inspection session not found.");
        }
        if (inspSession.Status != "InProgress")
        {
            throw new InvalidOperationException("Only InProgress inspection sessions can be completed (INB-032).");
        }

        GoodsReceipt? gr = await _db.GoodsReceipts
            .Include(g => g.Lines)
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(g => g.Id == inspSession.GoodsReceiptId, ct);
        if (gr is null)
        {
            throw new InvalidOperationException("Goods receipt not found.");
        }

        _branchGuard.RequireAccess(gr.BranchId);

        inspSession.Status = "Completed";
        inspSession.CompletedAt = DateTimeOffset.UtcNow;

        // INB-038: determine if all inspection-required lines have PendingQty = 0.
        bool anyInspectionRequired = false;
        bool allInspectionRequiredCompleted = true;
        foreach (GoodsReceiptLine line in gr.Lines)
        {
            ProductDto? product = await _productQuery.GetProductAsync(line.ProductId, ct);
            bool requiresInspection = product is not null && product.RequiresInspection;
            if (!requiresInspection) continue;

            anyInspectionRequired = true;
            decimal pendingQty = line.ReceivedQty - line.InspectedQty;
            if (pendingQty > 0m)
            {
                allInspectionRequiredCompleted = false;
            }
        }

        // If no inspection is required on any line, the GR should not be in
        // Under Inspection status; this is a defensive check.
        if (!anyInspectionRequired && gr.Status == GoodsReceiptStatus.UnderInspection)
        {
            gr.Status = GoodsReceiptStatus.Received;
        }
        else if (allInspectionRequiredCompleted)
        {
            // INB-038: all inspection-required lines fully inspected → Completed.
            gr.Status = GoodsReceiptStatus.Completed;
        }
        // Otherwise GR stays Under Inspection (partial inspection).

        gr.UpdatedAt = DateTimeOffset.UtcNow;

        // Build InspectionCompleted event payload per INB-034.
        bool isFinal = !anyInspectionRequired || allInspectionRequiredCompleted;
        var eventLines = new List<object>();
        foreach (InspectionLine inspLine in inspSession.Lines)
        {
            GoodsReceiptLine? grLine = gr.Lines.FirstOrDefault(l => l.Id == inspLine.GoodsReceiptLineId);
            if (grLine is null) continue;

            decimal inspectedQtyAfter = grLine.InspectedQty;
            decimal pendingQtyAfter = grLine.ReceivedQty - inspectedQtyAfter;

            eventLines.Add(new
            {
                inspectionSessionId = inspSession.Id,
                goodsReceiptId = gr.Id,
                goodsReceiptLineId = grLine.Id,
                productId = grLine.ProductId,
                receivedQty = grLine.ReceivedQty,
                inspectedQtyAfter,
                acceptedQtyDelta = inspLine.AcceptedQtyDelta,
                rejectedQtyDelta = inspLine.RejectedQtyDelta,
                pendingQtyAfter,
            });
        }

        var payload = new
        {
            inspectionSessionId = inspSession.Id,
            isFinal,
            goodsReceiptStatusAfter = gr.Status,
            correlationId = _correlationIdProvider.GetCorrelationId(),
            causationId = (string?)null,
            eventVersion = 1,
            lines = eventLines,
        };

        string payloadJson = JsonSerializer.Serialize(payload);

        await _outbox.EnqueueAsync(
            eventType: "InspectionCompleted",
            payloadJson: payloadJson,
            version: 1,
            correlationId: _correlationIdProvider.GetCorrelationId(),
            causationId: null,
            branchId: gr.BranchId.ToString(),
            ct);

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "InspectionSessionCompleted",
            entityType: "InspectionSession",
            entityId: sessionId.ToString(),
            branchId: gr.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _db.SaveChangesAsync(ct);
        await _idempotency.CompleteAsync(key, null, ct);
        await dbSession.CommitAsync(ct);
    }

    private string BuildKey(string commandType, string idempotencyKey)
    {
        string userId = _currentUser.UserId?.ToString() ?? "anonymous";
        return $"inspection:{commandType}:{userId}:{idempotencyKey}";
    }

    private static string ComputeIdHash(Guid id) => Hash(id.ToString());

    private static string ComputeCommandHash(Guid sessionId, Guid lineId, decimal acceptedQty, decimal rejectedQty)
    {
        var sb = new StringBuilder();
        sb.Append(sessionId).Append('|').Append(lineId).Append('|')
          .Append(acceptedQty).Append('|').Append(rejectedQty);
        return Hash(sb.ToString());
    }

    private static string Hash(string input)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(input);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}
