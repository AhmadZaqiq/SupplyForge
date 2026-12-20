namespace SupplyForge.PlatformCore.Contracts.Security;

/// <summary>
/// PLT-041/PLT-045: branch-scoped, searchable audit-log query (the read
/// counterpart of <c>IAuditWriter</c>). Implemented by PlatformCore
/// Infrastructure; consumers see only rows their branch scope permits
/// (BRN-001…014): company-wide/system scope sees every branch, a
/// branch-scoped caller sees only its own branches, and a caller with no
/// branch scope fails closed and sees nothing.
/// </summary>
public interface IAuditQuery
{
    /// <summary>
    /// Searches audit rows matching <paramref name="query"/> within the
    /// caller's branch scope, ordered newest-first (deterministic tie-break
    /// on <see cref="AuditLogEntryDto.Id"/>), one page at a time (PLT-076).
    /// Returned details are PLT-044-redacted.
    /// </summary>
    /// <exception cref="BranchNotFoundException">
    /// <see cref="AuditLogQuery.BranchId"/> was supplied but is outside the
    /// caller's scope (BRN-012: reported as not found, never disclosed).
    /// </exception>
    Task<AuditLogPageResult> SearchAsync(
        AuditLogQuery query,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// PLT-041 searchable filters: actor, entity type/id, action, correlation id,
/// branch and occurred-at date range. All filters are exact matches;
/// null means "no filter". Paging is 1-based (PLT-076).
/// </summary>
public sealed record AuditLogQuery(
    string? ActorId = null,
    string? ActorType = null,
    string? EntityType = null,
    string? EntityId = null,
    string? Action = null,
    Guid? BranchId = null,
    string? CorrelationId = null,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null,
    int Page = 1,
    int PageSize = AuditLogQuery.DefaultPageSizeValue)
{
    public const int DefaultPageSizeValue = 100;
    public const int MaxPageSizeValue = 1000;
}

/// <summary>One audit row as returned to callers (PLT-040/PLT-041 shape).</summary>
public sealed record AuditLogEntryDto(
    Guid Id,
    DateTimeOffset OccurredAt,
    string ActorType,
    string? ActorId,
    string Action,
    string? EntityType,
    string? EntityId,
    string? BranchId,
    string? DetailsJson,
    string? CorrelationId);

/// <summary>One page of audit search results plus the pre-paging total (PLT-076).</summary>
public sealed record AuditLogPageResult(
    IReadOnlyList<AuditLogEntryDto> Items,
    int TotalCount,
    int Page,
    int PageSize);
