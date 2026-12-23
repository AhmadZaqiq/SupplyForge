namespace SupplyForge.Integrations.Contracts.Outbox;

/// <summary>
/// OUT-03 / PLT-071: dead-letter read query contract (E1). Module-owned,
/// lives in Integrations.Contracts; implemented by Integrations.Infrastructure.
/// Host endpoints consume this contract only — they never query
/// IntegrationsDbContext directly (D-E4 Option B).
/// </summary>
public interface IOutboxQuery
{
    /// <summary>
    /// Returns dead-lettered outbox messages, newest first, paginated
    /// (ADR-006 §3): 1-based <paramref name="page"/>, <paramref name="pageSize"/>
    /// (default 20, max 100). Returns the page plus the pre-paging total. The
    /// DTO deliberately excludes <c>PayloadJson</c> and <c>LastError</c>
    /// (OUT-04 / PLT-044: sensitive data never exposed through the read API).
    /// </summary>
    Task<PagedResult<OutboxMessageDto>> GetDeadLetterAsync(
        int page, int pageSize, CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves minimal metadata (EventType, BranchId) for an outbox message by ID,
    /// for retry audit enrichment. Returns null when no row matches.
    /// </summary>
    Task<(string EventType, string? BranchId)?> GetOutboxMessageMetadataAsync(
        Guid messageId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Read-only projection of a dead-lettered outbox message. Excludes
/// <c>PayloadJson</c> and <c>LastError</c> to avoid sensitive data exposure.
/// </summary>
public sealed record OutboxMessageDto(
    Guid Id,
    string EventType,
    int Version,
    DateTimeOffset OccurredAt,
    string? CorrelationId,
    Guid? CausationId,
    string? BranchId,
    int AttemptCount,
    string Status,
    DateTimeOffset? NextAttemptAt);
