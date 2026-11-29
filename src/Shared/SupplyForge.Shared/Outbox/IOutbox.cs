namespace SupplyForge.Shared.Outbox;

/// <summary>
/// MOD-1a: only Integrations infrastructure writes OutboxMessage;
/// publishers call this interface inside their transaction.
/// </summary>
public interface IOutbox
{
    /// <param name="correlationId">
    /// OUT-06 / OUT-04: correlation id carried on the event (API → jobs →
    /// events → logs); null only when the publisher has no ambient
    /// correlation to attach.
    /// </param>
    /// <param name="causationId">
    /// OUT-04 / OUT-06: id of the message that caused this one (links a
    /// consumer's emitted event back to its source); null for a root event.
    /// </param>
    /// <param name="branchId">
    /// OUT-04: originating branch when the event is branch-scoped; null when
    /// the event is company-wide or branch-agnostic.
    /// </param>
    Task EnqueueAsync(
        string eventType,
        string payloadJson,
        int version,
        string? correlationId,
        Guid? causationId = null,
        string? branchId = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// MOD-1a: only Integrations infrastructure writes InboxMessage.
/// </summary>
public interface IInbox
{
    /// <summary>
    /// OUT-02: consumer-side dedupe by stable message/event id. Inserts a
    /// <c>Received</c> row and returns <c>true</c> when the id is new (the
    /// caller should deliver); returns <c>false</c> when a row already exists
    /// (a duplicate delivery — the caller must skip). The unique index on
    /// <c>MessageKey</c> is the final guard against a concurrent insert.
    /// </summary>
    Task<bool> TryRegisterAsync(
        Guid messageId,
        string eventType,
        string payloadJson,
        CancellationToken cancellationToken = default);

    Task MarkProcessedAsync(Guid messageId, CancellationToken cancellationToken = default);

    Task MarkFailedAsync(Guid messageId, string error, CancellationToken cancellationToken = default);
}
