namespace SupplyForge.Shared;

/// <summary>
/// One page of results plus the pre-paging total. Shape mirrors the
/// existing audit envelope <c>AuditLogPageResult</c> (PLT-076 / INV-013):
/// 1-based <see cref="Page"/>, <see cref="PageSize"/>, and the total row
/// count before paging. ADR-006 §3 requires every list endpoint to be
/// paginated with a deterministic sort and a unique tie-breaker.
/// </summary>
public sealed record PagedResult<T>(
    IReadOnlyList<T> Items,
    int TotalCount,
    int Page,
    int PageSize);