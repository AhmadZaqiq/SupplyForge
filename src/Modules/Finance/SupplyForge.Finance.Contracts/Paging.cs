namespace SupplyForge.Finance.Contracts;

/// <summary>
/// One page of results plus the pre-paging total. Shape mirrors the existing
/// audit envelope <c>AuditLogPageResult</c> (PLT-076 / INV-013): 1-based
/// <see cref="Page"/>, <see cref="PageSize"/>, and the total row count before
/// paging. ADR-006 §3 requires every list endpoint paginated with a
/// deterministic sort and a unique tie-breaker. Self-contained in the leaf
/// Contracts assembly (DM-8: no shared contracts assembly).
/// </summary>
public sealed record PagedResult<T>(
    IReadOnlyList<T> Items,
    int TotalCount,
    int Page,
    int PageSize);

/// <summary>
/// Shared offset-paging constants (ADR-006 recommendation, approved
/// 2026-11-16; owner instruction 2026-12-22): 1-based page, default page
/// size 20, server-side max 100. Out-of-bounds page/pageSize are rejected
/// with the 400 validation_failed shape (the HTTP endpoint) rather than
/// silently clamped; the pre-existing audit endpoint keeps its own clamp
/// (PLT-076/INV-013) and is unchanged.
/// </summary>
public static class Paging
{
    public const int DefaultPage = 1;
    public const int DefaultPageSize = 20;
    public const int MaxPageSize = 100;

    /// <summary>
    /// True when <paramref name="page"/>/<paramref name="pageSize"/> are
    /// within bounds (page &gt;= 1, 1 &lt;= pageSize &lt;= max).
    /// </summary>
    public static bool IsValid(int page, int pageSize) =>
        page >= DefaultPage && pageSize >= 1 && pageSize <= MaxPageSize;
}