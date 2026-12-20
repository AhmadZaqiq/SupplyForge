using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Inbound.Domain;
using SupplyForge.Inbound.Infrastructure.Data;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Outbox;

namespace SupplyForge.Inbound.Infrastructure.Services;

/// <summary>
/// Domain service for discrepancies (INB-050, INB-051). Records a discrepancy
/// against a goods receipt line when what was received differs from what was
/// expected: shortage, excess, wrong item, damage, or missing docs. Each
/// discrepancy carries type, quantity, and evidence. Publishing
/// <c>DiscrepancyRecorded</c> via the outbox notifies the buyer (INB-050).
/// Resolution (reason + audit) is tracked via ResolvedAt/ResolutionReason
/// (INB-051: closing PO with shortage).
/// </summary>
public sealed class DiscrepancyService
{
    private readonly InboundDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly ICorrelationIdProvider _correlationIdProvider;
    private readonly IIdempotencyStore _idempotency;
    private readonly IOutbox _outbox;
    private readonly IDbSessionFactory _sessionFactory;
    private readonly IBranchGuard _branchGuard;
    private readonly IAuditWriter _audit;

    public DiscrepancyService(
        InboundDbContext db,
        ICurrentUser currentUser,
        ICorrelationIdProvider correlationIdProvider,
        IIdempotencyStore idempotency,
        IOutbox outbox,
        IDbSessionFactory sessionFactory,
        IBranchGuard branchGuard,
        IAuditWriter audit)
    {
        _db = db;
        _currentUser = currentUser;
        _correlationIdProvider = correlationIdProvider;
        _idempotency = idempotency;
        _outbox = outbox;
        _sessionFactory = sessionFactory;
        _branchGuard = branchGuard;
        _audit = audit;
    }

    /// <summary>
    /// Records a discrepancy against a goods receipt line (INB-050). Idempotent
    /// by <paramref name="idempotencyKey"/>. Publishes <c>DiscrepancyRecorded</c>
    /// outbox event so the buyer can be notified.
    /// </summary>
    public async Task<Guid> CreateDiscrepancyAsync(
        Guid goodsReceiptLineId,
        string discrepancyType,
        decimal quantity,
        string evidence,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(discrepancyType))
        {
            throw new ArgumentException("Discrepancy type is required (INB-050).", nameof(discrepancyType));
        }
        if (!DiscrepancyType.IsValid(discrepancyType))
        {
            throw new ArgumentException(
                $"Invalid discrepancy type '{discrepancyType}'. Must be one of: shortage, excess, wrong_item, damage, missing_docs (INB-050).",
                nameof(discrepancyType));
        }
        if (quantity <= 0m)
        {
            throw new ArgumentException("Discrepancy quantity must be positive (INB-050).", nameof(quantity));
        }
        if (string.IsNullOrWhiteSpace(evidence))
        {
            throw new ArgumentException("Discrepancy evidence is required (INB-050).", nameof(evidence));
        }

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey(idempotencyKey);
        string hash = ComputeCommandHash(goodsReceiptLineId, discrepancyType, quantity, evidence);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                bool exists = await _db.Discrepancies.AnyAsync(d => d.Id == DeriveDiscrepancyId(key), ct);
                if (!exists)
                {
                    throw new InvalidOperationException("Idempotency replay found no discrepancy for the completed key (IDEM-03).");
                }
                await session.CommitAsync(ct);
                return DeriveDiscrepancyId(key);

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on discrepancy create (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        GoodsReceiptLine? line = await _db.GoodsReceiptLines
            .Include(l => l.GoodsReceipt)
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(l => l.Id == goodsReceiptLineId, ct);
        if (line is null)
        {
            throw new InvalidOperationException("Goods receipt line not found (INB-050).");
        }

        _branchGuard.RequireAccess(line.GoodsReceipt.BranchId);

        var discrepancy = new Discrepancy
        {
            Id = DeriveDiscrepancyId(key),
            GoodsReceiptLineId = line.Id,
            DiscrepancyType = discrepancyType,
            Quantity = quantity,
            Evidence = evidence.Trim(),
            DiscoveredAt = DateTimeOffset.UtcNow,
            DiscoveredByUserId = _currentUser.UserId,
            BranchId = line.GoodsReceipt.BranchId,
        };

        _db.Discrepancies.Add(discrepancy);
        await _db.SaveChangesAsync(ct);

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "DiscrepancyRecorded",
            entityType: "Discrepancy",
            entityId: discrepancy.Id.ToString(),
            branchId: discrepancy.BranchId.ToString(),
            detailsJson: null,
            ct);

        // Publish DiscrepancyRecorded outbox event for buyer notification (INB-050).
        string payload = JsonSerializer.Serialize(new
        {
            discrepancyId = discrepancy.Id,
            goodsReceiptLineId = line.Id,
            discrepancyType = discrepancy.DiscrepancyType,
            quantity = discrepancy.Quantity,
            evidence = discrepancy.Evidence,
            discoveredAt = discrepancy.DiscoveredAt,
            branchId = discrepancy.BranchId,
        });

        await _outbox.EnqueueAsync(
            eventType: "DiscrepancyRecorded",
            payloadJson: payload,
            version: 1,
            correlationId: _correlationIdProvider.GetCorrelationId(),
            causationId: null,
            branchId: discrepancy.BranchId.ToString(),
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
        return discrepancy.Id;
    }

    /// <summary>
    /// Resolves an open discrepancy with a reason (INB-051: closing PO with
    /// shortage reason + audit). Idempotent by <paramref name="idempotencyKey"/>.
    /// </summary>
    public async Task ResolveDiscrepancyAsync(
        Guid discrepancyId,
        string resolutionReason,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(resolutionReason))
        {
            throw new ArgumentException("Resolution reason is required (INB-051).", nameof(resolutionReason));
        }

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("resolve:" + idempotencyKey);
        string hash = ComputeIdHash(discrepancyId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on discrepancy resolve (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        Discrepancy? discrepancy = await _db.Discrepancies
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(d => d.Id == discrepancyId, ct);
        if (discrepancy is null)
        {
            throw new InvalidOperationException("Discrepancy not found (INB-051).");
        }

        _branchGuard.RequireAccess(discrepancy.BranchId);

        if (discrepancy.ResolvedAt is not null)
        {
            throw new InvalidOperationException("Discrepancy is already resolved (INB-051).");
        }

        discrepancy.ResolvedAt = DateTimeOffset.UtcNow;
        discrepancy.ResolutionReason = resolutionReason.Trim();

        await _db.SaveChangesAsync(ct);

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "DiscrepancyResolved",
            entityType: "Discrepancy",
            entityId: discrepancy.Id.ToString(),
            branchId: discrepancy.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    private string BuildKey(string idempotencyKey)
    {
        string userId = _currentUser.UserId?.ToString() ?? "anonymous";
        return $"discrepancy:{userId}:{idempotencyKey}";
    }

    private static Guid DeriveDiscrepancyId(string key)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return new Guid(hash.AsSpan(0, 16));
    }

    private static string ComputeCommandHash(Guid lineId, string type, decimal quantity, string evidence)
    {
        var sb = new StringBuilder();
        sb.Append(lineId).Append('|').Append(type).Append('|')
          .Append(quantity).Append('|').Append(evidence);
        return Hash(sb.ToString());
    }

    private static string ComputeIdHash(Guid id) => Hash(id.ToString());

    private static string Hash(string input)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(input);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}
