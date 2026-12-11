namespace SupplyForge.Host.Api;

public static class ApiRoutes
{
    /// <summary>NFR-044: versioned route prefix.</summary>
    public const string V1 = "/api/v1";

    public static class Auth
    {
        public const string Login = V1 + "/auth/login";
        public const string Refresh = V1 + "/auth/refresh";
        public const string Users = V1 + "/users";
    }

    public static class Notifications
    {
        public const string Mine = V1 + "/notifications";
        public const string Read = V1 + "/notifications/{id}/read";

        /// <summary>TD-2 manual mark-sent (ADR-008 explicit workflow).</summary>
        public const string MarkSent = V1 + "/notifications/{id}/mark-sent";
    }

    public static class Audit
    {
        /// <summary>AUDIT-READ-1 inc. 3: branch-scoped audit search (PLT-041/PLT-045).</summary>
        public const string Search = V1 + "/audit";
    }

    public static class Health
    {
        public const string Liveness = "/health";
    }

    /// <summary>A4 Fulfillment P1 surface (FUL-001…040): pick/pack/dispatch.</summary>
    public static class Fulfillment
    {
        public const string Base = V1 + "/fulfillment";

        /// <summary>FUL-001: create fulfillment order(s) from a confirmed Sales Order.</summary>
        public const string FromSalesOrder = Base + "/from-sales-order";

        /// <summary>FUL-001/FUL-010: read one fulfillment order with its pick list.</summary>
        public const string GetById = Base + "/{id:guid}";

        /// <summary>FUL-001: list fulfillment orders for a Sales Order.</summary>
        public const string BySalesOrder = Base + "/by-sales-order/{salesOrderId:guid}";

        /// <summary>FUL-011: claim a pending order (Pending→Released).</summary>
        public const string Claim = Base + "/{id:guid}/claim";

        /// <summary>FUL-012…014: confirm a pick (or short-pick with reason).</summary>
        public const string PickConfirmations = Base + "/{id:guid}/pick-confirmations";

        /// <summary>FUL-040: return picked goods Staging→Storage for one line.</summary>
        public const string ReturnPicked = Base + "/{id:guid}/lines/{lineId:guid}/return-picked";

        /// <summary>FUL-020/FUL-021: create a package from picked goods.</summary>
        public const string Packages = Base + "/{id:guid}/packages";

        /// <summary>FUL-002: mark a fully packed order ready for dispatch.</summary>
        public const string ReadyForDispatch = Base + "/{id:guid}/ready-for-dispatch";

        /// <summary>FUL-030…035: dispatch packed goods (TXN1, FUL-032).</summary>
        public const string Dispatch = Base + "/{id:guid}/dispatch";

        /// <summary>FUL-040: cancel a fulfillment order before dispatch.</summary>
        public const string Cancel = Base + "/{id:guid}/cancel";
    }

    public static class Outbox
    {
        /// <summary>OUT-03 / PLT-071: dead-letter read API (E1).</summary>
        public const string DeadLetter = V1 + "/integrations/outbox/dead-letter";

        /// <summary>OUT-03 / PLT-040: manual dead-letter retry API (E2).</summary>
        public const string Retry = V1 + "/integrations/outbox/{id:guid}/retry";
    }
}
