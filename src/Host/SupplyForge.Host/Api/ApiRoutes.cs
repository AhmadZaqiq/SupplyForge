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
        // PLT-013 password reset (email optional per Q-5/TD-2/ADR-008).
        public const string RequestPasswordReset = V1 + "/auth/password-reset/request";
        public const string ConfirmPasswordReset = V1 + "/auth/password-reset/confirm";
        public const string AdminResetUser = V1 + "/admin/users/{userId}/reset-password";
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
        public const string Readiness = "/health/ready";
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

        /// <summary>FUL-034: dispatch note HTML (read-only).</summary>
        public const string DispatchNote = Base + "/dispatches/{id:guid}";

        /// <summary>FUL-022: packing slip HTML (read-only).</summary>
        public const string PackingSlip = Base + "/dispatches/{id:guid}/packing-slip";
    }

    /// <summary>A4/SHIP-1 Shipping P1 surface (SHP-001, SHP-010…032).</summary>
    public static class Shipping
    {
        public const string Base = V1 + "/shipping";

        /// <summary>SHP-001: create a carrier master record.</summary>
        public const string CreateCarrier = Base + "/carriers";

        /// <summary>SHP-001: update a carrier master record.</summary>
        public const string UpdateCarrier = Base + "/carriers/{id:guid}";

        /// <summary>SHP-001: read one carrier.</summary>
        public const string GetCarrier = Base + "/carriers/{id:guid}";

        /// <summary>SHP-010: read one shipment with its lines.</summary>
        public const string GetShipment = Base + "/shipments/{id:guid}";

        /// <summary>SHP-010: list shipments of a Sales Order.</summary>
        public const string BySalesOrder = Base + "/shipments/by-sales-order/{salesOrderId:guid}";

        /// <summary>SHP-011: set manual tracking number / expected delivery date.</summary>
        public const string SetTrackingNumber = Base + "/shipments/{id:guid}/tracking-number";

        /// <summary>SHP-020…022: record a manual tracking event.</summary>
        public const string RecordTrackingEvent = Base + "/shipments/{id:guid}/tracking-events";

        /// <summary>SHP-020: read the tracking timeline.</summary>
        public const string Timeline = Base + "/shipments/{id:guid}/timeline";

        /// <summary>SHP-030/031: confirm delivery with proof.</summary>
        public const string ConfirmDelivery = Base + "/shipments/{id:guid}/confirm-delivery";

        /// <summary>SHP-032: record a failed delivery (retry date or return).</summary>
        public const string DeliveryFailure = Base + "/shipments/{id:guid}/delivery-failure";

        /// <summary>SHP-014: cancel a shipment before pickup.</summary>
        public const string CancelShipment = Base + "/shipments/{id:guid}/cancel";

        /// <summary>SHP-013: record estimated/actual shipping cost.</summary>
        public const string SetShippingCost = Base + "/shipments/{id:guid}/costs";

        /// <summary>SHP-023: run the overdue-exception sweep.</summary>
        public const string DetectOverdue = Base + "/shipments/detect-overdue";

        /// <summary>SHP-022: read the carrier status mapping table.</summary>
        public const string CarrierStatusMappings = Base + "/carrier-status-mappings";

        /// <summary>SHP-022: create/update one carrier status mapping.</summary>
        public const string UpsertCarrierStatusMapping = Base + "/carrier-status-mappings";
    }

    /// <summary>FIN-HTTP (B-12 Option B): Finance AR surface under /api/v1/finance.</summary>
    public static class Finance
    {
        public const string Base = V1 + "/finance";

        /// <summary>FIN-020/022: list customer invoices (filters: customerId, status, branchId).</summary>
        public const string CustomerInvoices = Base + "/customer-invoices";

        /// <summary>FIN-020/022: read one customer invoice with lines and coverage.</summary>
        public const string CustomerInvoice = Base + "/customer-invoices/{id:guid}";

        /// <summary>FIN-030: record a customer payment (Idempotency-Key required).</summary>
        public const string RecordCustomerPayment = Base + "/customer-payments";

        /// <summary>FIN-030/FIN-047: allocate a payment across invoices (Idempotency-Key required).</summary>
        public const string AllocateCustomerPayment = Base + "/customer-payments/{id:guid}/allocations";

        /// <summary>FIN-030 (AR reversal; PRD FIN-014 is AP-side): reverse a customer payment (Idempotency-Key required).</summary>
        public const string ReverseCustomerPayment = Base + "/customer-payments/{id:guid}/reverse";

        /// <summary>FIN-025: create a customer credit note Draft (Idempotency-Key required).</summary>
        public const string CreateCustomerCreditNote = Base + "/customer-credit-notes";

        /// <summary>FIN-025: list customer credit notes (filters: customerInvoiceId, customerId, status).</summary>
        public const string CustomerCreditNotes = Base + "/customer-credit-notes";

        /// <summary>FIN-025: read one customer credit note.</summary>
        public const string CustomerCreditNote = Base + "/customer-credit-notes/{id:guid}";

        /// <summary>FIN-025/FIN-CALC-13: apply a credit note (Idempotency-Key required).</summary>
        public const string ApplyCustomerCreditNote = Base + "/customer-credit-notes/{id:guid}/apply";

        /// <summary>FIN-025: void a credit note (Idempotency-Key required; blocked when it would reopen Paid).</summary>
        public const string VoidCustomerCreditNote = Base + "/customer-credit-notes/{id:guid}/void";
    }

    public static class Outbox
    {
        /// <summary>OUT-03 / PLT-071: dead-letter read API (E1).</summary>
        public const string DeadLetter = V1 + "/integrations/outbox/dead-letter";

        /// <summary>OUT-03 / PLT-040: manual dead-letter retry API (E2).</summary>
        public const string Retry = V1 + "/integrations/outbox/{id:guid}/retry";
    }

    /// <summary>PRC-060 / B3 Reporting: PO promised-vs-actual comparison data.</summary>
    public static class Reporting
    {
        /// <summary>PRC-060: list PO promised-vs-actual comparison rows.</summary>
        public const string PurchaseOrderComparison = V1 + "/reporting/purchase-order-comparison";
    }
}
