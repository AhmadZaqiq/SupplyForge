using Microsoft.EntityFrameworkCore;
using SupplyForge.Integrations.Domain;
using SupplyForge.Integrations.Infrastructure.Data;
using SupplyForge.Shared.Outbox;

namespace SupplyForge.Integrations.Infrastructure.Outbox;

/// <summary>
/// MOD-1a writer for OutboxMessage / InboxMessage (OUT-01).
/// <c>EnqueueAsync</c> must run inside the caller's transaction (ADR-003
/// ambient session) so the outbox row commits and rolls back with the domain
/// change; <c>IInbox</c> marks address InboxMessage, never OutboxMessage.
/// </summary>
public sealed class Outbox : IOutbox, IInbox
{
    private readonly IntegrationsDbContext _db;
    private readonly TimeProvider _clock;

    public Outbox(IntegrationsDbContext db, TimeProvider clock)
    {
        _db = db;
        _clock = clock;
    }

    public async Task EnqueueAsync(
        string eventType,
        string payloadJson,
        int version,
        string? correlationId,
        Guid? causationId = null,
        string? branchId = null,
        CancellationToken cancellationToken = default)
    {
        // OUT-01 / A0-8 item 5: an autocommitted enqueue would survive a
        // rollback of the domain change it describes. The ambient session
        // (ADR-003) enlists this context in a shared transaction; without
        // one there is nothing to join — fail fast instead of writing.
        if (_db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                "IOutbox.EnqueueAsync requires an active transaction: begin an IDbSession " +
                "(IDbSessionFactory.BeginAsync) before publishing (OUT-01).");
        }

        _db.OutboxMessages.Add(new OutboxMessage
        {
            Id = Guid.NewGuid(),
            EventType = eventType,
            Version = version,
            PayloadJson = payloadJson,
            Status = "Pending",
            OccurredAt = _clock.GetUtcNow(),
            CorrelationId = correlationId,
            CausationId = causationId,
            BranchId = branchId,
        });

        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task<bool> TryRegisterAsync(
        Guid messageId,
        string eventType,
        string payloadJson,
        CancellationToken cancellationToken = default)
    {
        // OUT-02: dedupe by stable message/event id. A row that already exists
        // (any status) means this delivery is a duplicate — skip. The unique
        // index on MessageKey is the final guard if two consumers race.
        var existing = await _db.InboxMessages
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == messageId, cancellationToken);
        if (existing is not null)
        {
            return false;
        }

        _db.InboxMessages.Add(new InboxMessage
        {
            Id = messageId,
            MessageKey = messageId.ToString(),
            EventType = eventType,
            PayloadJson = payloadJson,
            Status = "Received",
            ReceivedAt = _clock.GetUtcNow(),
        });

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException)
        {
            // A concurrent insert won the unique index — this is a duplicate.
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    public async Task MarkProcessedAsync(Guid messageId, CancellationToken cancellationToken = default)
    {
        var msg = await _db.InboxMessages.FindAsync([messageId], cancellationToken)
            ?? throw new InvalidOperationException($"Inbox message {messageId} not found.");

        msg.Status = "Processed";
        msg.ProcessedAt = _clock.GetUtcNow();
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task MarkFailedAsync(Guid messageId, string error, CancellationToken cancellationToken = default)
    {
        var msg = await _db.InboxMessages.FindAsync([messageId], cancellationToken)
            ?? throw new InvalidOperationException($"Inbox message {messageId} not found.");

        msg.Status = "Failed";
        msg.LastError = error;
        await _db.SaveChangesAsync(cancellationToken);
    }
}
