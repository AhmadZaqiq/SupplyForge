namespace SupplyForge.Integrations.Infrastructure.Outbox;

/// <summary>
/// OUT-04: the event metadata + payload handed to an in-process consumer after
/// the outbox row is claimed. Field names map 1:1 to the PRD's required event
/// metadata (event id, type, version, occurred time, correlation id, causation
/// id, branch id when relevant, payload).
/// </summary>
public sealed record OutboxEventEnvelope(
    Guid EventId,
    string Type,
    int Version,
    DateTimeOffset OccurredAt,
    string? CorrelationId,
    Guid? CausationId,
    string? BranchId,
    string Payload);

/// <summary>
/// OUT-07 / MOD-TXN-01: an in-process consumer of a delivered outbox event.
/// No message broker is involved — the dispatcher invokes consumers in-process
/// after the producing transaction has committed (MOD-TXN-03). Consumers must
/// be idempotent: OUT-02 guarantees at-least-once delivery, so the same
/// <see cref="OutboxEventEnvelope.EventId"/> may be delivered more than once
/// (the dispatcher dedupes via <c>InboxMessage</c>, but a crash between
/// delivery and the processed-mark can still re-deliver).
/// </summary>
public interface IOutboxConsumer
{
    /// <summary>OUT-04 <c>Type</c> this consumer handles (exact match).</summary>
    string EventType { get; }

    /// <summary>
    /// Handle one delivered event. Throwing marks the attempt failed (retry /
    /// dead-letter per OUT-03); the call runs outside any database transaction
    /// (MOD-TXN-02), so an external call here never holds a DB transaction open.
    /// </summary>
    Task HandleAsync(OutboxEventEnvelope envelope, CancellationToken cancellationToken = default);
}