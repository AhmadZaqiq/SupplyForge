using SupplyForge.PlatformCore.Contracts.Security;

namespace SupplyForge.Inbound.Infrastructure.Data;

/// <summary>
/// Default <see cref="ICurrentBranchScope"/> values for Inbound (A2-2b).
/// Kept in Inbound.Infrastructure.Data so Inbound does not reference
/// Procurement.Infrastructure (MOD-1): the fail-closed no-scope is the default
/// for design-time and tests, and the explicit system scope is created by
/// Platform Core and set by the Host.
/// </summary>
public static class BranchScopeDefaults
{
    /// <summary>Fail-closed scope: no branch access (Q-E).</summary>
    public static ICurrentBranchScope NoScope { get; } = new NoScopeImpl();
}

internal sealed class NoScopeImpl : ICurrentBranchScope
{
    public IReadOnlyList<Guid> BranchIds { get; } = Array.Empty<Guid>();

    public IReadOnlyList<Guid> GetAccessibleBranchIds() => Array.Empty<Guid>();

    public bool IsCompanyWide => false;

    public bool IsSystem => false;

    public bool HasNoBranchAccess => true;

    public bool CanAccess(Guid branchId) => false;
}
