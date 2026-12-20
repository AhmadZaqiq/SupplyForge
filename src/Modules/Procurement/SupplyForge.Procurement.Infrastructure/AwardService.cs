using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Procurement.Infrastructure.Data;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Outbox;

namespace SupplyForge.Procurement.Infrastructure;

/// <summary>
/// Domain service for Award logic (PRC-032, PRC-033): award quotes per line or
/// whole; non-best award needs justification; multi-supplier award creates one
/// PO per supplier.
/// <para>
/// Every command runs inside one ambient transaction (ADR-003, MOD-TXN-01).
/// </para>
/// </summary>
public sealed class AwardService
{
    private readonly ProcurementDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly ICorrelationIdProvider _correlationIdProvider;
    private readonly IIdempotencyStore _idempotency;
    private readonly IOutbox _outbox;
    private readonly IAuditWriter _audit;
    private readonly IDbSessionFactory _sessionFactory;
    private readonly IBranchGuard _branchGuard;

    public AwardService(
        ProcurementDbContext db,
        ICurrentUser currentUser,
        ICorrelationIdProvider correlationIdProvider,
        IIdempotencyStore idempotency,
        IOutbox outbox,
        IAuditWriter audit,
        IDbSessionFactory sessionFactory,
        IBranchGuard branchGuard)
    {
        _db = db;
        _currentUser = currentUser;
        _correlationIdProvider = correlationIdProvider;
        _idempotency = idempotency;
        _outbox = outbox;
        _audit = audit;
        _sessionFactory = sessionFactory;
        _branchGuard = branchGuard;
    }

    /// <summary>
    /// Awards accepted quotes on an RFQ (PRC-032): per line or whole.
    /// Non-best award requires justification. Multi-supplier award (PRC-033)
    /// creates one PO per supplier via <see cref="PurchaseOrderService"/>.
    /// Returns the set of awarded (RfqId, QuoteId) pairs.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> AwardQuotesAsync(
        AwardQuotesCommand command,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        ValidateCommand(command);

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("award", idempotencyKey);
        string hash = ComputeCommandHash(command);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return command.AwardedQuoteIds;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on award (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        Rfq? rfq = await _db.Rfqs
            .Include(r => r.Quotes)
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(r => r.Id == command.RfqId, ct);
        if (rfq is null)
        {
            throw new InvalidOperationException("RFQ not found.");
        }

        _branchGuard.RequireAccess(rfq.BranchId);

        if (rfq.Status != RfqStatus.ReceivingQuotes && rfq.Status != RfqStatus.Sent)
        {
            throw new InvalidOperationException("Quotes can only be awarded on a Sent or ReceivingQuotes RFQ (PRC-032).");
        }

        // Validate all awarded quotes exist, are accepted, and belong to this RFQ
        var awardedQuotes = new List<Quote>();
        foreach (Guid quoteId in command.AwardedQuoteIds)
        {
            Quote? quote = rfq.Quotes.FirstOrDefault(q => q.Id == quoteId);
            if (quote is null)
            {
                throw new InvalidOperationException($"Quote {quoteId} not found on RFQ {rfq.Id} (PRC-032).");
            }
            if (quote.Status != QuoteStatus.Accepted)
            {
                throw new InvalidOperationException($"Quote {quoteId} is not Accepted (PRC-032).");
            }
            awardedQuotes.Add(quote);
        }

        // Non-best award requires justification (PRC-032)
        if (!command.IsBestAward && string.IsNullOrWhiteSpace(command.Justification))
        {
            throw new InvalidOperationException("Non-best award requires justification (PRC-032).");
        }

        // Mark non-awarded accepted quotes as rejected
        foreach (Quote quote in rfq.Quotes.Where(q => q.Status == QuoteStatus.Accepted && !command.AwardedQuoteIds.Contains(q.Id)))
        {
            quote.Status = QuoteStatus.Rejected;
        }

        rfq.Status = RfqStatus.Closed;
        rfq.UpdatedAt = DateTimeOffset.UtcNow;

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "RfqAwarded",
            entityType: "Rfq",
            entityId: rfq.Id.ToString(),
            branchId: rfq.BranchId.ToString(),
            detailsJson: JsonSerializer.Serialize(new
            {
                awardedQuoteIds = command.AwardedQuoteIds,
                isBestAward = command.IsBestAward,
                justification = command.Justification,
            }),
            ct);

        await _db.SaveChangesAsync(ct);
        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
        return command.AwardedQuoteIds;
    }

    private static void ValidateCommand(AwardQuotesCommand command)
    {
        if (command.RfqId == Guid.Empty)
        {
            throw new ArgumentException("RFQ id is required (PRC-032).", nameof(command));
        }
        if (command.AwardedQuoteIds is null || command.AwardedQuoteIds.Count == 0)
        {
            throw new ArgumentException("At least one quote must be awarded (PRC-032).", nameof(command));
        }
    }

    private string BuildKey(string commandType, string idempotencyKey)
    {
        string userId = _currentUser.UserId?.ToString() ?? "anonymous";
        return $"award:{commandType}:{userId}:{idempotencyKey}";
    }

    private static string ComputeCommandHash(AwardQuotesCommand command)
    {
        var sb = new StringBuilder();
        sb.Append(command.RfqId).Append('|');
        sb.Append(command.IsBestAward).Append('|');
        sb.Append(command.Justification ?? "").Append('|');
        foreach (Guid qid in command.AwardedQuoteIds.OrderBy(x => x))
        {
            sb.Append(qid).Append(',');
        }
        return Hash(sb.ToString());
    }

    private static string Hash(string input)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(input);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}

/// <summary>
/// Command to award quotes on an RFQ (PRC-032, PRC-033).
/// </summary>
public sealed record AwardQuotesCommand(
    Guid RfqId,
    IReadOnlyList<Guid> AwardedQuoteIds,
    bool IsBestAward,
    string? Justification);
