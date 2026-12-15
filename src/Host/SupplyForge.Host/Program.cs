using Microsoft.AspNetCore.Authorization;
using SupplyForge.Host;
using SupplyForge.Host.Api;
using SupplyForge.Host.Authorization;
using SupplyForge.Host.Endpoints;
using SupplyForge.Host.Integrations;
using SupplyForge.Host.Middleware;
using SupplyForge.Host.OpenApi;
using SupplyForge.Host.RateLimiting;
using SupplyForge.MasterData.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Security;

var builder = WebApplication.CreateBuilder(args);

// INT-052: OpenAPI from code; ADR-006 §8–9 — both auth schemes documented,
// per-endpoint security from endpoint metadata (SupplyForgeOpenApi).
builder.Services.AddOpenApi(options => options.UseSupplyForgeConventions());
builder.Services.AddSupplyForge(builder.Configuration, builder.Environment);
builder.Services.AddProblemDetails();

var app = builder.Build();

app.UseMiddleware<CorrelationAndProblemDetailsMiddleware>();

// SEC-04 (A0-2): forwarded client IPs are opt-in and proxy-gated; off in the
// A0 topology, where the socket peer is the real client.
var rateLimitOptions = AuthRateLimitOptions.Bind(builder.Configuration);
if (rateLimitOptions.EnableForwardedHeaders)
{
    app.UseForwardedHeaders();
}

// The rate-limit policy needs the login user name from the body first.
app.UseMiddleware<LoginBodyBufferingMiddleware>();
app.UseRateLimiter();

if (app.Environment.IsDevelopment())
{
    // INT-052: the generated document must be reachable in dev. Explicit
    // AllowAnonymous — the fail-closed FallbackPolicy (PLT-022) otherwise
    // challenges the unauthenticated GET (401) like any protected endpoint.
    app.MapOpenApi().AllowAnonymous();
}

app.UseAuthentication();
app.UseAuthorization();

// A1-4 Part 2: resolve the caller's branch scope per request and scope the
// ambient accessor for the rest of the request (fail closed, Q-E).
app.UseMiddleware<BranchScopeMiddleware>();

app.MapGet(ApiRoutes.Health.Liveness, () => Results.Ok(new { status = "healthy" }))
    // Intentionally public liveness probe (PLT-022 coverage: explicit AllowAnonymous).
    .AllowAnonymous();
app.MapAuthEndpoints();
app.MapNotificationEndpoints();
app.MapOutboxEndpoints();
app.MapAuditEndpoints();
app.MapFulfillmentEndpoints();
app.MapShippingEndpoints();
app.MapFinanceEndpoints();
app.MapApiKeyEndpoints();

// PLT-020 / PLT-ROLE-1 (A0-3 Step 3): seed the permission catalogue and the
// system role bundles before serving traffic. Idempotent get-or-insert, so a
// restart or a parallel Host instance is a no-op (no migration involved).
using (var seedScope = app.Services.CreateScope())
{
    var catalogueSeed = seedScope.ServiceProvider.GetRequiredService<PlatformCatalogueSeed>();
    await catalogueSeed.EnsureSeededAsync(app.Lifetime.ApplicationStopping);

    // A1-1 (MD-001, MD-002): company singleton + three v1 branches, same
    // idempotent first-run shape. Returns false when the master_data
    // migration has not been applied to this database yet — expected on a
    // database that predates A1, and never a reason to refuse traffic.
    // A1-4 Part 2 (Q-E option a): seed runs under the explicit system scope,
    // set on the scoped holder for this scope only — never reachable from HTTP.
    var holder = seedScope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
    holder.Scope = SystemBranchScope.Create();
    var masterDataSeed = seedScope.ServiceProvider.GetRequiredService<MasterDataSeed>();
    if (!await masterDataSeed.EnsureSeededAsync(app.Lifetime.ApplicationStopping))
    {
        app.Logger.LogWarning(
            "Master Data seed skipped: the master_data schema is not present in this database. " +
            "Apply the SupplyForge.MasterData.Infrastructure migration to seed the company singleton and branches.");
    }

    // E2: Integrations module permission codes + CompanyAdministrator mappings,
    // seeded into PlatformCoreDbContext by the Host composition root. Idempotent
    // get-or-insert; safe on every restart.
    var integrationsSeed = seedScope.ServiceProvider.GetRequiredService<IntegrationsSeed>();
    await integrationsSeed.EnsureSeededAsync(app.Lifetime.ApplicationStopping);

    // A4 INC5: Fulfillment module permission codes + CompanyAdministrator
    // mappings (agent default — owner review). Idempotent get-or-insert.
    var fulfillmentSeed = seedScope.ServiceProvider.GetRequiredService<SupplyForge.Host.Fulfillment.FulfillmentSeed>();
    await fulfillmentSeed.EnsureSeededAsync(app.Lifetime.ApplicationStopping);

    // SHIP-1 INC3: Shipping module permission codes + CompanyAdministrator
    // mappings (agent default — owner review). Idempotent get-or-insert.
    var shippingSeed = seedScope.ServiceProvider.GetRequiredService<SupplyForge.Host.Shipping.ShippingSeed>();
    await shippingSeed.EnsureSeededAsync(app.Lifetime.ApplicationStopping);

    // FIN-HTTP INC1 (B-12 Option B): Finance AR permission codes +
    // CompanyAdministrator mappings. Idempotent get-or-insert.
    var financeArSeed = seedScope.ServiceProvider.GetRequiredService<SupplyForge.Host.Finance.FinanceArSeed>();
    await financeArSeed.EnsureSeededAsync(app.Lifetime.ApplicationStopping);
}

app.Run();

public partial class Program;
