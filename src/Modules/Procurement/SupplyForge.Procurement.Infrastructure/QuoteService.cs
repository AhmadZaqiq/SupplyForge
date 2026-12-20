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
/// Domain service for Quote lifecycle (PRC-022): a buyer enters quotes
/// (price, qty, lead time, validity, terms) against an RFQ. Quote statuses:
/// Received, Accepted, Rejected, Expired. No supplier portal — quotes are
/// entered by a buyer.
/// <para>
/// Every command runs inside one ambient transaction (ADR-003, MOD-TXN-01).
/// </para>
/// </summary>
public sealed class QuoteService
{
    private readonly ProcurementDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly ICorrelationIdProvider _correlationIdProvider;
    private readonly IIdempotencyStore _idempotency;
    private readonly IOutbox _outbox;
    private readonly IAuditWriter _audit;
    private readonly IDbSessionFactory _sessionFactory;
    private readonly IBranchGuard _branchGuard;

    public QuoteService(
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
    /// Enters a buyer quote against an RFQ (PRC-022). Idempotent by
    /// <paramref name="idempotencyKey"/>.
    /// </summary>
    public async Task<Guid> EnterQuoteAsync(
        EnterQuoteCommand command,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        ValidateCommand(command);

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("enter", idempotencyKey);
        string hash = ComputeCommandHash(command);
        Guid quoteId = DeriveQuoteId(key);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                bool exists = await _db.Quotes.AnyAsync(q => q.Id == quoteId, ct);
                if (!exists)
                {
                    throw new InvalidOperationException("Idempotency replay found no quote for the completed key (IDEM-03).");
                }
                await session.CommitAsync(ct);
                return quoteId;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on quote enter (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        Rfq? rfq = await _db.Rfqs.IgnoreQueryFilters().FirstOrDefaultAsync(r => r.Id == command.RfqId, ct);
        if (rfq is null)
        {
            throw new InvalidOperationException("RFQ not found.");
        }

        if (rfq.Status != RfqStatus.Sent && rfq.Status != RfqStatus.ReceivingQuotes)
        {
            throw new InvalidOperationException("Quotes can only be entered against a Sent or ReceivingQuotes RFQ (PRC-022).");
        }

        var quote = new Quote
        {
            Id = quoteId,
            RfqId = command.RfqId,
            SupplierId = command.SupplierId,
            Price = command.Price,
            Qty = command.Qty,
            LeadTimeDays = command.LeadTimeDays,
            ValidUntil = command.ValidUntil,
            Terms = command.Terms,
            Status = QuoteStatus.Received,
            ReceivedAt = DateTimeOffset.UtcNow,
        };

        foreach (QuoteLineInput line in command.Lines)
        {
            quote.Lines.Add(new QuoteLine
            {
                Id = Guid.NewGuid(),
                QuoteId = quote.Id,
                ProductId = line.ProductId,
                Qty = line.Qty,
                Unit = line.Unit,
            });
        }

        _db.Quotes.Add(quote);
        await _db.SaveChangesAsync(ct);

        // Move RFQ to ReceivingQuotes on first quote
        if (rfq.Status == RfqStatus.Sent)
        {
            rfq.Status = RfqStatus.ReceivingQuotes;
            rfq.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
        }

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "QuoteEntered",
            entityType: "Quote",
            entityId: quote.Id.ToString(),
            branchId: rfq.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
        return quote.Id;
    }

    /// <summary>
    /// Accepts a quote (Received → Accepted). Other quotes on the same RFQ
    /// are not automatically rejected — award logic decides (PRC-032).
    /// </summary>
    public async Task AcceptQuoteAsync(
        Guid quoteId,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("accept", idempotencyKey);
        string hash = ComputeIdHash(quoteId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on quote accept (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        Quote? quote = await _db.Quotes
            .Include(q => q.Rfq)
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(q => q.Id == quoteId, ct);
        if (quote is null)
        {
            throw new InvalidOperationException("Quote not found.");
        }

        _branchGuard.RequireAccess(quote.Rfq!.BranchId);

        if (quote.Status != QuoteStatus.Received)
        {
            throw new InvalidOperationException("Only Received quotes can be accepted (PRC-022).");
        }

        quote.Status = QuoteStatus.Accepted;
        quote.AcceptedAt = DateTimeOffset.UtcNow;

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "QuoteAccepted",
            entityType: "Quote",
            entityId: quote.Id.ToString(),
            branchId: quote.Rfq.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _db.SaveChangesAsync(ct);
        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Rejects a quote (Received → Rejected).
    /// </summary>
    public async Task RejectQuoteAsync(
        Guid quoteId,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("reject", idempotencyKey);
        string hash = ComputeIdHash(quoteId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on quote reject (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        Quote? quote = await _db.Quotes
            .Include(q => q.Rfq)
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(q => q.Id == quoteId, ct);
        if (quote is null)
        {
            throw new InvalidOperationException("Quote not found.");
        }

        _branchGuard.RequireAccess(quote.Rfq!.BranchId);

        if (quote.Status != QuoteStatus.Received)
        {
            throw new InvalidOperationException("Only Received quotes can be rejected (PRC-022).");
        }

        quote.Status = QuoteStatus.Rejected;

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "QuoteRejected",
            entityType: "Quote",
            entityId: quote.Id.ToString(),
            branchId: quote.Rfq.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _db.SaveChangesAsync(ct);
        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    private static void ValidateCommand(EnterQuoteCommand command)
    {
        if (command.RfqId == Guid.Empty)
        {
            throw new ArgumentException("RFQ id is required (PRC-022).", nameof(command));
        }
        if (command.SupplierId == Guid.Empty)
        {
            throw new ArgumentException("Supplier id is required (PRC-022).", nameof(command));
        }
        if (command.Price <= 0m)
        {
            throw new ArgumentException("Quote price must be positive (PRC-022).", nameof(command));
        }
        if (command.Qty <= 0m)
        {
            throw new ArgumentException("Quote qty must be positive (PRC-022).", nameof(command));
        }
        if (command.LeadTimeDays < 0)
        {
            throw new ArgumentException("Quote lead time cannot be negative (PRC-022).", nameof(command));
        }
        if (command.ValidUntil <= DateTimeOffset.UtcNow)
        {
            throw new ArgumentException("Quote valid-until must be in the future (PRC-022).", nameof(command));
        }
        if (command.Lines is null || command.Lines.Count == 0)
        {
            throw new ArgumentException("At least one quote line is required (PRC-022).", nameof(command));
        }
    }

    private string BuildKey(string commandType, string idempotencyKey)
    {
        string userId = _currentUser.UserId?.ToString() ?? "anonymous";
        return $"quote:{commandType}:{userId}:{idempotencyKey}";
    }

    private static Guid DeriveQuoteId(string key)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return new Guid(hash.AsSpan(0, 16));
    }

    private static string ComputeCommandHash(EnterQuoteCommand command)
    {
        var sb = new StringBuilder();
        sb.Append(command.RfqId).Append('|');
        sb.Append(command.SupplierId).Append('|');
        sb.Append(command.Price).Append('|');
        sb.Append(command.Qty).Append('|');
        sb.Append(command.LeadTimeDays).Append('|');
        sb.Append(command.ValidUntil.ToString("O")).Append('|');
        sb.Append(command.Terms).Append('|');
        foreach (QuoteLineInput line in command.Lines)
        {
            sb.Append(line.ProductId).Append(',')
              .Append(line.Qty).Append(',')
              .Append(line.Unit).Append(';');
        }
        return Hash(sb.ToString());
    }

    private static string ComputeIdHash(Guid quoteId) => Hash(quoteId.ToString());

    private static string Hash(string input)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(input);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}

/// <summary>
/// Command to enter a buyer quote (PRC-022).
/// </summary>
public sealed record EnterQuoteCommand(
    Guid RfqId,
    Guid SupplierId,
    decimal Price,
    decimal Qty,
    int LeadTimeDays,
    DateTimeOffset ValidUntil,
    string Terms,
    IReadOnlyList<QuoteLineInput> Lines);

/// <summary>
/// A single quote line input (PRC-022).
/// </summary>
public sealed record QuoteLineInput(
    Guid ProductId,
    decimal Qty,
    string Unit);
