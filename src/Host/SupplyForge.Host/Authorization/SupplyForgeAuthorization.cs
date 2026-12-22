using Microsoft.AspNetCore.Authorization;
using SupplyForge.Fulfillment.Contracts;
using SupplyForge.Integrations.Contracts.Security;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Shipping.Contracts;

namespace SupplyForge.Host.Authorization;

/// <summary>
/// Authorization policy names and options for SupplyForge (PLT-022, SEC-10).
/// FallbackPolicy and DefaultPolicy both fail closed. Endpoints must declare
/// an explicit perm:* policy, <see cref="CreateUserPolicy"/>, or AllowAnonymous.
/// </summary>
public static class SupplyForgeAuthorization
{
    /// <summary>POST /api/v1/users bootstrap policy (full handler lands in A0-3 Step 4).</summary>
    public const string CreateUserPolicy = "create-user";
    public const string ResetPasswordPolicy = PermissionPolicyPrefix + PermissionCodes.PlatformUserManage;

    /// <summary>Permission policy prefix; evaluated by <see cref="PermissionPolicyProvider"/> + IPermissionResolver (A0-3 Step 2).</summary>
    public const string PermissionPolicyPrefix = "perm:";

    // Codes come from PermissionCodes (PLT-020) so every policy name matches
    // the catalogue row the resolver looks up; the startup seed
    // (PlatformCatalogueSeed) guarantees those rows exist.
    public const string NotificationReadPolicy = PermissionPolicyPrefix + PermissionCodes.PlatformNotificationRead;
    /// <summary>AUDIT-READ-1 inc. 3: perm:platform.audit.read — audit search API (PLT-045).</summary>
    public const string AuditReadPolicy = PermissionPolicyPrefix + PermissionCodes.PlatformAuditRead;
    public const string NotificationRaisePolicy = PermissionPolicyPrefix + PermissionCodes.PlatformNotificationRaise;
    public const string ApiKeyManagePolicy = PermissionPolicyPrefix + PermissionCodes.PlatformApiKeyManage;

    /// <summary>E1: perm:integrations.outbox.read — dead-letter read API.</summary>
    public const string OutboxReadPolicy = PermissionPolicyPrefix + IntegrationsPermissionCodes.OutboxRead;

    /// <summary>E2: perm:integrations.outbox.retry — manual dead-letter retry API.</summary>
    public const string OutboxRetryPolicy = PermissionPolicyPrefix + IntegrationsPermissionCodes.OutboxRetry;

    /// <summary>A4: perm:fulfillment.read — fulfillment order/pick-list reads (FUL-001/FUL-010).</summary>
    public const string FulfillmentReadPolicy = PermissionPolicyPrefix + FulfillmentPermissionCodes.Read;

    /// <summary>A4: perm:fulfillment.pick.execute — create/claim/pick/return/cancel (FUL-001…014, FUL-040).</summary>
    public const string FulfillmentPickExecutePolicy = PermissionPolicyPrefix + FulfillmentPermissionCodes.PickExecute;

    /// <summary>A4: perm:fulfillment.dispatch.execute — pack/ready/dispatch (FUL-020…035).</summary>
    public const string FulfillmentDispatchExecutePolicy = PermissionPolicyPrefix + FulfillmentPermissionCodes.DispatchExecute;

    /// <summary>SHIP-1: perm:shipping.carrier.manage — carrier master writes (SHP-001).</summary>
    public const string ShippingCarrierManagePolicy = PermissionPolicyPrefix + ShippingPermissionCodes.CarrierManage;

    /// <summary>SHIP-1: perm:shipping.shipment.read — shipment/timeline/mapping reads (SHP-010…022).</summary>
    public const string ShippingShipmentReadPolicy = PermissionPolicyPrefix + ShippingPermissionCodes.ShipmentRead;

    /// <summary>SHIP-1: perm:shipping.shipment.manage — shipment lifecycle commands (SHP-011…032).</summary>
    public const string ShippingShipmentManagePolicy = PermissionPolicyPrefix + ShippingPermissionCodes.ShipmentManage;

    /// <summary>FIN-HTTP INC1: perm:finance.customerinvoice.read — customer invoice reads (FIN-020/022).</summary>
    public const string FinanceCustomerInvoiceReadPolicy = PermissionPolicyPrefix + PermissionCodes.FinanceCustomerInvoiceRead;

    /// <summary>FIN-HTTP INC3: perm:finance.customercreditnote.read — customer credit note reads (FIN-025).</summary>
    public const string FinanceCustomerCreditNoteReadPolicy = PermissionPolicyPrefix + PermissionCodes.FinanceCustomerCreditNoteRead;

    /// <summary>FIN-HTTP INC2: perm:finance.payment.record — record/reverse customer payments (FIN-030).</summary>
    public const string FinancePaymentRecordPolicy = PermissionPolicyPrefix + PermissionCodes.FinancePaymentRecord;

    /// <summary>FIN-HTTP INC2: perm:finance.payment.allocate — allocate customer payments (FIN-030, FIN-047).</summary>
    public const string FinancePaymentAllocatePolicy = PermissionPolicyPrefix + PermissionCodes.FinancePaymentAllocate;

    /// <summary>FIN-HTTP INC3: perm:finance.creditnote.create — create customer credit notes (FIN-025).</summary>
    public const string FinanceCreditNoteCreatePolicy = PermissionPolicyPrefix + PermissionCodes.FinanceCreditNoteCreate;

    /// <summary>FIN-HTTP INC3: perm:finance.creditnote.apply — apply customer credit notes (FIN-025, FIN-CALC-13).</summary>
    public const string FinanceCreditNoteApplyPolicy = PermissionPolicyPrefix + PermissionCodes.FinanceCreditNoteApply;

    /// <summary>FIN-HTTP INC3: perm:finance.creditnote.void — void customer credit notes (FIN-025).</summary>
    public const string FinanceCreditNoteVoidPolicy = PermissionPolicyPrefix + PermissionCodes.FinanceCreditNoteVoid;

    /// <summary>
    /// Configures fail-closed FallbackPolicy + DefaultPolicy and named policies.
    /// Extracted so unit tests can evaluate the same options the Host uses.
    /// </summary>
    public static void Configure(AuthorizationOptions options)
    {
        // No endpoint authorization metadata → deny (anonymous and authenticated).
        options.FallbackPolicy = new AuthorizationPolicyBuilder()
            .AddRequirements(new FailClosedAuthorizationRequirement())
            .Build();

        // Bare RequireAuthorization() / bare IAuthorizeData selects DefaultPolicy → deny.
        options.DefaultPolicy = new AuthorizationPolicyBuilder()
            .AddRequirements(new FailClosedAuthorizationRequirement())
            .Build();

        // A0-3 Step 4: create-user gate (replaces the temporary always-true
        // policy). The handler allows anonymous creation only while the Users
        // table is empty (bootstrap window); afterwards it requires an
        // authenticated caller with platform.user.manage. No
        // RequireAuthenticatedUser on purpose: the bootstrap window must let
        // anonymous through, and failure still surfaces as 401/403 (SEC-13).
        options.AddPolicy(CreateUserPolicy, policy =>
            policy.AddRequirements(new CreateUserAuthorizationRequirement()));

        // B4-4: ApiKey scheme policy — authenticates /api/v1/api-keys/me via
        // the X-Api-Key header (ApiKeyAuthenticationHandler) instead of JWT.
        options.AddPolicy("ApiKey", policy =>
        {
            policy.RequireAuthenticatedUser();
            policy.AuthenticationSchemes.Add("ApiKey");
        });

        // perm:* policies are deliberately NOT registered here. They are built
        // on demand by PermissionPolicyProvider from the perm: prefix, so every
        // current or future catalogue code carries PermissionRequirement and is
        // evaluated through IPermissionResolver. A pre-registered policy would
        // be returned instead of the provider's and could skip the permission
        // requirement entirely (fail open).
    }

    public static IServiceCollection AddSupplyForgeAuthorization(this IServiceCollection services)
    {
        // Register before AddAuthorization: its TryAdd keeps this provider and
        // does not re-add DefaultAuthorizationPolicyProvider for perm:* names.
        services.AddSingleton<IAuthorizationPolicyProvider, PermissionPolicyProvider>();

        services.AddSingleton<IAuthorizationHandler, FailClosedAuthorizationHandler>();

        // Scoped: depends on IUserAccountState + IPermissionResolver → scoped
        // DbContext. The transient IAuthorizationHandlerProvider resolves
        // handlers per scope.
        services.AddScoped<IAuthorizationHandler, PermissionAuthorizationHandler>();
        services.AddScoped<IAuthorizationHandler, CreateUserAuthorizationHandler>();

        services.AddAuthorization(Configure);
        return services;
    }
}
