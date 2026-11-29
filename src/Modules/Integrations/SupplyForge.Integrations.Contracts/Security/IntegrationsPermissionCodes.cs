namespace SupplyForge.Integrations.Contracts.Security;

/// <summary>
/// D-E1: Integrations module-owned permission codes (stable, lowercase).
/// Defined here (not in PlatformCore's shared catalogue) so the codes remain
/// module-owned; the Host orchestrates their insertion into
/// PlatformCoreDbContext.Permissions via IntegrationsSeed (composition root,
/// no Integrations.Infrastructure → PlatformCore.Infrastructure reference).
/// Referenced by Host policies (SupplyForgeAuthorization) and the seed.
/// </summary>
public static class IntegrationsPermissionCodes
{
    /// <summary>GET /api/v1/integrations/outbox/dead-letter (Company Administrator only).</summary>
    public const string OutboxRead = "integrations.outbox.read";

    /// <summary>POST /api/v1/integrations/outbox/{id}/retry (Company Administrator only).</summary>
    public const string OutboxRetry = "integrations.outbox.retry";
}
