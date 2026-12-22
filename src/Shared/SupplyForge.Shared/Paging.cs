namespace SupplyForge.Shared;

/// <summary>
/// Shared offset-paging constants (ADR-006 recommendation, approved
/// 2026-11-16; owner instruction 2026-12-22): 1-based page, default page
/// size 20, server-side max 100. New list endpoints reject a page/pageSize
/// outside these bounds with the shared 400 validation shape rather than
/// silently clamping; the pre-existing audit endpoint keeps its own
/// clamp (PLT-076/INV-013) and is unchanged.
/// </summary>
public static class Paging
{
    public const int DefaultPage = 1;
    public const int DefaultPageSize = 20;
    public const int MaxPageSize = 100;

    /// <summary>
    /// Returns true when <paramref name="page"/>/<paramref name="pageSize"/>
    /// are within the accepted bounds (page &gt;= 1, 1 &lt;= pageSize &lt;= max).
    /// </summary>
    public static bool IsValid(int page, int pageSize) =>
        page >= DefaultPage && pageSize >= 1 && pageSize <= MaxPageSize;
}