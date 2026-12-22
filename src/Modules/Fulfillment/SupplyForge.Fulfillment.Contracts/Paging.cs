namespace SupplyForge.Fulfillment.Contracts;

/// <summary>
/// One page of results plus the pre-paging total (PLT-076 / ADR-006 §3),
/// 1-based <see cref="Page"/>/<see cref="PageSize"/> and the pre-paging
/// total. Self-contained in the leaf Contracts assembly (DM-8).
/// </summary>
public sealed record PagedResult<T>(
    IReadOnlyList<T> Items,
    int TotalCount,
    int Page,
    int PageSize);

/// <summary>Offset-paging constants (ADR-006 recommendation; owner 2026-12-22).</summary>
public static class Paging
{
    public const int DefaultPage = 1;
    public const int DefaultPageSize = 20;
    public const int MaxPageSize = 100;

    /// <summary>True when page/pageSize are within bounds.</summary>
    public static bool IsValid(int page, int pageSize) =>
        page >= DefaultPage && pageSize >= 1 && pageSize <= MaxPageSize;
}