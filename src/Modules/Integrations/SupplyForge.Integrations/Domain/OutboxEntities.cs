namespace SupplyForge.Integrations.Domain;

/// <summary>
/// MOD-1a: OutboxMessage / InboxMessage owned by Integrations infrastructure.
/// Publishers enqueue via IOutbox inside their transaction (MOD-3, OUT-01).
/// </summary>
public class OutboxMessage
{
    public Guid Id { get; set; }
    public string EventType { get; set; } = string.Empty;
    public int Version { get; set; } = 1;
    public string PayloadJson { get; set; } = string.Empty;
    public string Status { get; set; } = "Pending";
    public DateTimeOffset OccurredAt { get; set; }
    public DateTimeOffset? ProcessedAt { get; set; }
    public int AttemptCount { get; set; }
    public string? LastError { get; set; }
    public string? CorrelationId { get; set; }

    /// <summary>OUT-04 / OUT-06: id of the message that caused this one.</summary>
    public Guid? CausationId { get; set; }

    /// <summary>OUT-04: originating branch when the event is branch-scoped.</summary>
    public string? BranchId { get; set; }

    /// <summary>OUT-03: earliest time the next delivery attempt may run (null = due now).</summary>
    public DateTimeOffset? NextAttemptAt { get; set; }

    /// <summary>
    /// OUT-02: lease start for the in-flight claim. A <c>Processing</c> row
    /// whose lease has expired is reclaimed (at-least-once across crashes).
    /// </summary>
    public DateTimeOffset? ClaimedAt { get; set; }

    /// <summary>
    /// OUT-02 (Batch D.1): fencing token for the current claim generation.
    /// Minted on every claim; cleared on reclaim/completion. A worker may only
    /// record an outcome when its <see cref="ClaimId"/> still matches — a stale
    /// worker whose lease expired and was reclaimed can never overwrite the
    /// newer owner's state.
    /// </summary>
    public Guid? ClaimId { get; set; }
}

public class InboxMessage
{
    public Guid Id { get; set; }
    /// <summary>Consumer-side idempotency (message id or hash).</summary>
    public string MessageKey { get; set; } = string.Empty;
    public string EventType { get; set; } = string.Empty;
    public string PayloadJson { get; set; } = string.Empty;
    public string Status { get; set; } = "Received";
    public DateTimeOffset ReceivedAt { get; set; }
    public DateTimeOffset? ProcessedAt { get; set; }
    public string? LastError { get; set; }
}

public class IntegrationLog
{
    public Guid Id { get; set; }
    public string Adapter { get; set; } = string.Empty;
    public string Level { get; set; } = "Info";
    public string Message { get; set; } = string.Empty;
    public string? DetailsJson { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public string? CorrelationId { get; set; }
}
