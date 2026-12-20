namespace SupplyForge.Shared.Data;

/// <summary>
/// D-14 §6 retry support: when an operation is replayed in a fresh DI scope
/// (fresh DbContexts, so no stale change-tracker state survives a rolled-back
/// transaction), the child scope's branch-scope holder starts fail-closed by
/// default. This helper carries the caller's branch scope object across into
/// the child scope's holder so authorization sees the same world on replay.
/// The holder type lives in PlatformCore.Infrastructure, which Inventory /
/// Inbound infrastructure must not reference (Contracts-only rule), so it is
/// located by name at runtime — the single sanctioned reflection point for
/// scope propagation. If the holder type is absent (unit-test hosts without
/// PlatformCore.Infrastructure), propagation is a no-op.
/// </summary>
public static class BranchScopePropagation
{
    private const string HolderTypeName =
        "SupplyForge.PlatformCore.Infrastructure.Security.BranchScopeHolder";

    private static readonly Type? HolderType = AppDomain.CurrentDomain.GetAssemblies()
        .Select(assembly => assembly.GetType(HolderTypeName))
        .FirstOrDefault(type => type is not null);

    /// <summary>
    /// Sets the child scope holder's <c>Scope</c> property to
    /// <paramref name="parentScope"/> (an <c>ICurrentBranchScope</c> instance
    /// resolved from the caller's scope). No-op when either argument is null
    /// or the holder is not registered in the child scope.
    /// </summary>
    public static void Apply(IServiceProvider childScopeServices, object? parentScope)
    {
        if (parentScope is null || HolderType is null)
        {
            return;
        }

        var holder = childScopeServices.GetService(HolderType);
        HolderType.GetProperty("Scope")?.SetValue(holder, parentScope);
    }
}
