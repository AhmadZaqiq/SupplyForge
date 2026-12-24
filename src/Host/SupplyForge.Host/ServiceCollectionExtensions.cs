using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using SupplyForge.Finance.Contracts.InvoiceGeneration;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.Host.Auth;
using SupplyForge.Host.Authentication;
using SupplyForge.Host.Authorization;
using SupplyForge.Host.Fulfillment;
using SupplyForge.Host.Integrations;
using SupplyForge.Host.Shipping;
using SupplyForge.Host.Notifications;
using SupplyForge.Host.RateLimiting;
using SupplyForge.PlatformCore.Application.Email;
using SupplyForge.PlatformCore.Application.Security;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Application.Auth;
using SupplyForge.PlatformCore.Infrastructure.Application.Integrations;
using SupplyForge.PlatformCore.Infrastructure.Application.Notifications;
using SupplyForge.PlatformCore.Infrastructure.Data;
using SupplyForge.Inventory.Contracts.Availability;
using SupplyForge.Integrations.Contracts.Outbox;
using SupplyForge.Integrations.Infrastructure.Outbox;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.PlatformCore.Infrastructure.Services;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Notifications;

namespace SupplyForge.Host;

public static class ServiceCollectionExtensions
{
    // A0-8 / SEC-20: the development placeholder shipped in appsettings.json.
    // The guard in AddSupplyForge fails startup outside Development while this
    // value is still configured; ArchitectureTests runs that guard against the
    // real appsettings.json, so the constant and the file cannot drift apart.
    private const string DevelopmentPlaceholderSecret =
        "SupplyForge_Dev_AccessTokenSecret_ChangeMe_0123456789";

    public static IServiceCollection AddSupplyForge(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        var connectionString = configuration.GetConnectionString("SupplyForge")
            ?? throw new InvalidOperationException("Connection string 'SupplyForge' is missing.");

        services.AddDbContext<PlatformCoreDbContext>(options =>
            options.UseSqlServer(connectionString, sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", PlatformCoreDbContext.Schema)));

        services.AddDbContext<SupplyForge.Integrations.Infrastructure.Data.IntegrationsDbContext>(options =>
            options.UseSqlServer(connectionString, sql =>
                sql.MigrationsHistoryTable(
                    "__EFMigrationsHistory",
                    SupplyForge.Integrations.Infrastructure.Data.IntegrationsDbContext.Schema)));

        // A1-1 (MD-001/MD-002): Master Data module, same single connection and
        // per-module schema history table as the other modules (ADR-003).
        services.AddDbContext<SupplyForge.MasterData.Infrastructure.Data.MasterDataDbContext>(options =>
            options.UseSqlServer(connectionString, sql =>
                sql.MigrationsHistoryTable(
                    "__EFMigrationsHistory",
                    SupplyForge.MasterData.Infrastructure.Data.MasterDataDbContext.Schema)));

        // A1-5: Inventory module DbContext (ledger). Same single connection,
        // per-module schema history table (ADR-003).
        services.AddDbContext<SupplyForge.Inventory.Infrastructure.Data.InventoryDbContext>(options =>
            options.UseSqlServer(connectionString, sql =>
                sql.MigrationsHistoryTable(
                    "__EFMigrationsHistory",
                    SupplyForge.Inventory.Infrastructure.Data.InventoryDbContext.Schema)));

        // A2-1b: Procurement module DbContext (requisitions). Same single
        // connection, per-module schema history table (ADR-003).
        services.AddDbContext<SupplyForge.Procurement.Infrastructure.Data.ProcurementDbContext>(options =>
            options.UseSqlServer(connectionString, sql =>
                sql.MigrationsHistoryTable(
                    "__EFMigrationsHistory",
                    SupplyForge.Procurement.Infrastructure.Data.ProcurementDbContext.Schema)));

        // B1: Finance module DbContext (invoice generation). Same single
        // connection, per-module schema history table (ADR-003).
        services.AddDbContext<SupplyForge.Finance.Infrastructure.Data.FinanceDbContext>(options =>
            options.UseSqlServer(connectionString, sql =>
                sql.MigrationsHistoryTable(
                    "__EFMigrationsHistory",
                    SupplyForge.Finance.Infrastructure.Data.FinanceDbContext.Schema)));

        // A2: Inbound module DbContext (expected deliveries, goods receipts,
        // inspections, discrepancies). Same single connection, per-module
        // schema history table (ADR-003). Required so the Inbound query/command
        // services (e.g. AcceptedQtyQueryService for FIN-003) resolve, and so
        // the ambient session can enlist it (MOD-TXN-01/04).
        services.AddDbContext<SupplyForge.Inbound.Infrastructure.Data.InboundDbContext>(options =>
            options.UseSqlServer(connectionString, sql =>
                sql.MigrationsHistoryTable(
                    "__EFMigrationsHistory",
                    SupplyForge.Inbound.Infrastructure.Data.InboundDbContext.Schema)));

        // A3: Sales module DbContext (sales orders). Same single connection,
        // per-module schema history table (ADR-003).
        services.AddDbContext<SupplyForge.Sales.Infrastructure.Data.SalesDbContext>(options =>
            options.UseSqlServer(connectionString, sql =>
                sql.MigrationsHistoryTable(
                    "__EFMigrationsHistory",
                    SupplyForge.Sales.Infrastructure.Data.SalesDbContext.Schema)));

        // A4: Shipping module DbContext (carriers, SHP-001). Same single
        // connection, per-module schema history table (ADR-003).
        services.AddDbContext<SupplyForge.Shipping.Infrastructure.Data.ShippingDbContext>(options =>
            options.UseSqlServer(connectionString, sql =>
                sql.MigrationsHistoryTable(
                    "__EFMigrationsHistory",
                    SupplyForge.Shipping.Infrastructure.Data.ShippingDbContext.Schema)));

        // A4: Fulfillment module DbContext (pick/pack/dispatch, FUL-001…035).
        // Same single connection, per-module schema history table (ADR-003).
        services.AddDbContext<SupplyForge.Fulfillment.Infrastructure.Data.FulfillmentDbContext>(options =>
            options.UseSqlServer(connectionString, sql =>
                sql.MigrationsHistoryTable(
                    "__EFMigrationsHistory",
                    SupplyForge.Fulfillment.Infrastructure.Data.FulfillmentDbContext.Schema)));

        // B3: Reporting module DbContext (read model, event-only). Same single
        // connection, per-module schema history table (ADR-003).
        services.AddDbContext<SupplyForge.Reporting.Infrastructure.Data.ReportingDbContext>(options =>
            options.UseSqlServer(connectionString, sql =>
                sql.MigrationsHistoryTable(
                    "__EFMigrationsHistory",
                    SupplyForge.Reporting.Infrastructure.Data.ReportingDbContext.Schema)));

        services.AddScoped<PlatformSharedServices>();        // PLT-041/PLT-045: branch-scoped audit search (service layer only;
        // HTTP exposure is a separate, later step).
        services.AddScoped<IAuditQuery, AuditQueryService>();
        services.AddScoped<IAuditWriter>(sp => sp.GetRequiredService<PlatformSharedServices>());
        services.AddScoped<SupplyForge.Shared.Idempotency.IIdempotencyStore>(sp =>
            sp.GetRequiredService<PlatformSharedServices>());
        // IDEM-06: expired-key reclamation sweeper (background worker below).
        services.AddScoped<SupplyForge.Shared.Idempotency.IIdempotencyCleanup>(sp =>
            sp.GetRequiredService<PlatformSharedServices>());
        services.AddScoped<SupplyForge.Shared.Sequencing.IDocumentSequenceService>(sp =>
            sp.GetRequiredService<PlatformSharedServices>());
        services.AddScoped<INotificationStore>(sp => sp.GetRequiredService<PlatformSharedServices>());
        services.AddScoped<SupplyForge.Shared.Jobs.IJobRunStore>(sp =>
            sp.GetRequiredService<PlatformSharedServices>());

        services.AddScoped<SupplyForge.Integrations.Infrastructure.Outbox.Outbox>();
        services.AddScoped<SupplyForge.Shared.Outbox.IOutbox>(sp =>
            sp.GetRequiredService<SupplyForge.Integrations.Infrastructure.Outbox.Outbox>());
        services.AddScoped<SupplyForge.Shared.Outbox.IInbox>(sp =>
            sp.GetRequiredService<SupplyForge.Integrations.Infrastructure.Outbox.Outbox>());

        // E1: dead-letter read query contract — EF Core impl in Integrations.Infrastructure.
        services.AddScoped<IOutboxQuery, OutboxQuery>();

        // OUT-02 / OUT-03 / INT-003: reliable at-least-once outbox dispatcher.
        // Bound and validated at startup like EmailOptions so an invalid config
        // fails closed before any traffic is served. The hosted worker drives
        // the (scoped) dispatcher; consumers are registered by later slices
        // (Reporting projections, etc.) — with none, delivery is a valid no-op
        // (OUT-07 in-process pub/sub with zero subscribers).
        var outboxOptions = configuration.GetSection(OutboxOptions.SectionName).Get<OutboxOptions>()
            ?? new OutboxOptions();
        outboxOptions.Validate();
        services.AddSingleton(outboxOptions);
        services.AddScoped<SupplyForge.Integrations.Infrastructure.Outbox.OutboxDispatcher>();
        services.AddHostedService<SupplyForge.Host.Integrations.OutboxDispatcherWorker>();
        // IDEM-06: periodically reclaim expired, completed idempotency keys.
        services.AddSingleton(new SupplyForge.Host.Integrations.IdempotencyCleanupOptions());
        services.AddHostedService<SupplyForge.Host.Integrations.IdempotencyCleanupWorker>();

        services.AddSingleton(TimeProvider.System);

        // ADR-008 / PLT-051 / PLT-052: email side-channel configuration,
        // bound and validated at startup like AuthRateLimitOptions so an
        // unsupported Email:Mode (e.g. Smtp before the adapter exists) fails
        // closed before any traffic is served. Defaults preserve A0 behavior:
        // Fake sender, no injected failures, three attempts with backoff.
        var emailOptions = configuration.GetSection(EmailOptions.SectionName).Get<EmailOptions>()
            ?? new EmailOptions();
        emailOptions.Validate();
        services.AddSingleton(emailOptions);
        services.AddSingleton<IEmailSender, FakeEmailSender>();

        var jwtIssuer = configuration["Auth:Issuer"]
            ?? throw new InvalidOperationException("Auth:Issuer is missing.");
        var jwtAudience = configuration["Auth:Audience"]
            ?? throw new InvalidOperationException("Auth:Audience is missing.");
        var jwtSecret = configuration["Auth:AccessTokenSecret"]
            ?? throw new InvalidOperationException("Auth:AccessTokenSecret is missing.");

        // Signing-key sanity at startup (ADR-004: HS256 needs >= 32 bytes).
        if (Encoding.UTF8.GetByteCount(jwtSecret) < 32)
        {
            throw new InvalidOperationException(
                "Auth:AccessTokenSecret must be at least 32 bytes (set via environment variable Auth__AccessTokenSecret).");
        }

        // A0-8 / SEC-20: outside Development the repository placeholder must
        // never sign tokens — a Production/Docker start with the checked-in
        // dev secret fails fast instead of serving real sessions. The message
        // names the setting only, never the value (SEC-23).
        if (!environment.IsDevelopment() && jwtSecret == DevelopmentPlaceholderSecret)
        {
            throw new InvalidOperationException(
                "Auth:AccessTokenSecret is still the repository development placeholder. " +
                "Set it via the environment (Auth__AccessTokenSecret) or a secret store before running outside Development.");
        }

        services.AddSingleton<IAccessTokenIssuer>(sp =>
            new JwtAccessTokenIssuer(
                jwtIssuer,
                jwtAudience,
                jwtSecret,
                sp.GetRequiredService<TimeProvider>()));

        services.AddScoped<AuthService>(sp => new AuthService(
            sp.GetRequiredService<PlatformCoreDbContext>(),
            sp.GetRequiredService<IAuditWriter>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<IAccessTokenIssuer>(),
            sp.GetRequiredService<IPermissionResolver>(),
            sp.GetRequiredService<SupplyForge.Shared.Data.IDbSessionFactory>()));

        // PLT-013: password reset (expiring single-use link + admin fallback); email optional per Q-5/TD-2/ADR-008.
        services.AddScoped<PasswordResetService>(sp => new PasswordResetService(
            sp.GetRequiredService<PlatformCoreDbContext>(),
            sp.GetRequiredService<IEmailSender>(),
            sp.GetRequiredService<IAuditWriter>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<SupplyForge.Shared.Data.IDbSessionFactory>(),
            sp.GetRequiredService<IConfiguration>()));

        // PLT-022 / A0-3 Step 4: bootstrap-window state behind the create-user
        // policy (Application interface, Infrastructure implementation).
        services.AddScoped<IUserAccountState, UserAccountState>();

        services.AddScoped<ApiKeyService>();

        // A0-6 / ADR-003 / MOD-TXN-02: raise = session commit then email;
        // extracted from the endpoint so the ordering is testable.
        services.AddScoped<NotificationRaiseService>();

        // ADR-008 / PLT-051 / PLT-052: delivery state machine shared by the
        // inline raise attempt, the TD-2 mark-sent endpoint, and the retry
        // worker (adapter call always outside any session, MOD-TXN-02).
        services.AddScoped<NotificationDeliveryService>();

        // PLT-052 / INT-003: async retry with exponential backoff + jitter;
        // max attempts leaves the row Failed — dead-letter, visible in the
        // read API. Registered unconditionally; Email:Mode decides behavior.
        services.AddHostedService<NotificationRetryWorker>();

        // PLT-020 / SEC-10 (A0-3 Step 2): perm:* policy evaluation resolves
        // current permissions server-side per request (ADR-004).
        services.AddScoped<IPermissionResolver, PermissionResolver>();

        // PLT-020 / PLT-ROLE-1 (A0-3 Step 3): permission catalogue + system
        // role-bundle seed, invoked once at Host startup (Program.cs).
        services.AddScoped<PlatformCatalogueSeed>();

        // E2: Integrations module permission codes + CompanyAdministrator
        // mappings, seeded into PlatformCoreDbContext by the Host composition
        // root (no Integrations.Infrastructure → PlatformCore.Infrastructure reference).
        services.AddScoped<IntegrationsSeed>();

        // A4 INC5: Fulfillment module permission codes + CompanyAdministrator
        // mappings, same Host-composition-root pattern as IntegrationsSeed.
        services.AddScoped<FulfillmentSeed>();

        // SHIP-1 INC3: Shipping module permission codes + CompanyAdministrator
        // mappings, same Host-composition-root pattern as FulfillmentSeed.
        services.AddScoped<ShippingSeed>();

        // FIN-HTTP INC1 (B-12 Option B): Finance AR permission codes +
        // CompanyAdministrator mappings, same Host-composition-root pattern.
        services.AddScoped<SupplyForge.Host.Finance.FinanceArSeed>();

        // A1-1: company singleton + three-branch first-run seed (MD-001,
        // MD-002), next to the platform catalogue seed in Program.cs.
        services.AddScoped<SupplyForge.MasterData.Infrastructure.Data.MasterDataSeed>();

        // A1-5 Increment 2: atomic movement poster.
        services.AddScoped<SupplyForge.Inventory.Infrastructure.StockMovementPoster>();
        // D-14: reservation options bound from "Inventory:Reservation" (default OFF).
        var reservationOptions = new SupplyForge.Inventory.Infrastructure.InventoryReservationOptions();
        configuration.GetSection(SupplyForge.Inventory.Infrastructure.InventoryReservationOptions.SectionName)
            .Bind(reservationOptions);
        reservationOptions.Validate();
        // Register IOptions<> so StockMovementPoster can inject it.
        services.AddOptions<SupplyForge.Inventory.Infrastructure.InventoryReservationOptions>()
            .Bind(configuration.GetSection(SupplyForge.Inventory.Infrastructure.InventoryReservationOptions.SectionName));
        // D-14: reservation command service + contract (INV-020…026).
        // Registered only when Inventory:Reservation:Enabled is true (default OFF).
        // When OFF, IReservationCommand resolves to DisabledReservationCommand which
        // throws ReservationDisabledException on every call.
        if (reservationOptions.Enabled)
        {
            services.AddScoped<SupplyForge.Inventory.Infrastructure.ReservationService>();
            services.AddScoped<SupplyForge.Inventory.Contracts.Reservation.IReservationCommand,
                SupplyForge.Inventory.Infrastructure.ReservationService>();
        }
        else
        {
            services.AddScoped<SupplyForge.Inventory.Contracts.Reservation.IReservationCommand,
                SupplyForge.Inventory.Infrastructure.DisabledReservationCommand>();
        }
        // A2: Inbound → Inventory command contracts (INB-025, INB-060).
        services.AddScoped<SupplyForge.Inventory.Contracts.Receipt.IInventoryReceiptCommand,
            SupplyForge.Inventory.Infrastructure.InventoryReceiptCommand>();
        services.AddScoped<SupplyForge.Inventory.Contracts.Receipt.IPutAwayCommand,
            SupplyForge.Inventory.Infrastructure.PutAwayCommand>();
        // A2: Inbound → Inventory supplier-return command contract (INB-041).
        services.AddScoped<SupplyForge.Inventory.Contracts.Receipt.ISupplierReturnCommand,
            SupplyForge.Inventory.Infrastructure.SupplierReturnCommand>();
        services.AddScoped<SupplyForge.MasterData.Contracts.Location.ILocationQuery,
            SupplyForge.MasterData.Infrastructure.Location.LocationQuery>();
        // A2: Inbound → MasterData product query contract (INB-030).
        services.AddScoped<SupplyForge.MasterData.Contracts.Product.IProductQuery,
            SupplyForge.MasterData.Infrastructure.ProductQuery>();
        // MOD-11/FIN-041: Finance → MasterData customer credit query contract.
        services.AddScoped<SupplyForge.MasterData.Contracts.Customer.ICustomerQuery,
            SupplyForge.MasterData.Infrastructure.CustomerQuery>();

        // A1-7: transfer / adjustment / opening import orchestrators.
        services.AddScoped<SupplyForge.Inventory.Infrastructure.TransferOrchestrator>();
        services.AddScoped<SupplyForge.Inventory.Infrastructure.AdjustmentOrchestrator>();
        services.AddScoped<SupplyForge.Inventory.Infrastructure.OpeningImportOrchestrator>();

        // A2-1b: purchase requisition command service (PRC-001, PRC-002).
        services.AddScoped<SupplyForge.Procurement.Infrastructure.RequisitionCommandService>();
        // A2: Inbound → Procurement PO receipt update contract (PRC-055, PRC-051).
        services.AddScoped<SupplyForge.Procurement.Contracts.Receipt.IPurchaseOrderReceiptUpdate,
            SupplyForge.Procurement.Infrastructure.PurchaseOrderReceiptUpdate>();
        // A2: Inbound module services (expected deliveries, goods receipt,
        // inspection, putaway, discrepancies) + incoming projection query (INB-001).
        services.AddScoped<SupplyForge.Inbound.Infrastructure.Services.ExpectedDeliveryService>();
        services.AddScoped<SupplyForge.Inbound.Infrastructure.Services.GoodsReceiptService>();
        services.AddScoped<SupplyForge.Inbound.Infrastructure.Services.InspectionService>();
        services.AddScoped<SupplyForge.Inbound.Infrastructure.Services.PutawayService>();
        services.AddScoped<SupplyForge.Inbound.Infrastructure.Services.DiscrepancyService>();
        services.AddScoped<SupplyForge.Inbound.Infrastructure.Services.SupplierReturnService>();
        services.AddScoped<SupplyForge.Inbound.Contracts.Incoming.IIncomingProjectionQuery,
            SupplyForge.Inbound.Infrastructure.Services.IncomingProjectionQuery>();

        // A3: Sales order command + query services (SAL-030 draft creation).
        services.AddScoped<SupplyForge.Sales.Infrastructure.SalesOrderService>();
        services.AddScoped<SupplyForge.Sales.Contracts.ISalesOrderStatusCommand>(sp =>
            sp.GetRequiredService<SupplyForge.Sales.Infrastructure.SalesOrderService>());
        services.AddScoped<SupplyForge.Sales.Contracts.ISalesOrderQuery,
            SupplyForge.Sales.Infrastructure.SalesOrderQueryService>();
        // A3: Sales availability query (SAL-033/040) — delegates to Inventory contract.
        services.AddScoped<SupplyForge.Sales.Contracts.ISalesAvailabilityQuery,
            SupplyForge.Sales.Infrastructure.SalesAvailabilityQuery>();
        // A3: tax rate query contract (SAL-023) — Master Data provider.
        services.AddScoped<SupplyForge.MasterData.Contracts.Tax.ITaxRateQuery,
            SupplyForge.MasterData.Infrastructure.TaxRateQuery>();

        // A4: Fulfillment command/query services (FUL-001…). Reads reservations
        // and locations through contracts only (MOD-2).
        services.AddScoped<SupplyForge.Fulfillment.Infrastructure.FulfillmentService>();
        services.AddScoped<SupplyForge.Fulfillment.Contracts.IFulfillmentQuery,
            SupplyForge.Fulfillment.Infrastructure.FulfillmentQueryService>();
        services.AddScoped<SupplyForge.Fulfillment.Contracts.IDispatchQuery,
            SupplyForge.Fulfillment.Infrastructure.DispatchQueryService>();
        services.AddScoped<SupplyForge.Inventory.Contracts.Reservation.IReservationQuery,
            SupplyForge.Inventory.Infrastructure.ReservationQueryService>();

        // A4: carrier master command + query services (SHP-001).
        services.AddScoped<SupplyForge.Shipping.Infrastructure.CarrierService>();
        services.AddScoped<SupplyForge.Shipping.Contracts.ICarrierQuery,
            SupplyForge.Shipping.Infrastructure.CarrierQueryService>();
        // SHIP-1 INC1: shipment creation from dispatch (SHP-010) + reads.
        services.AddScoped<SupplyForge.Shipping.Infrastructure.ShipmentService>();
        services.AddScoped<SupplyForge.Shipping.Contracts.IShipmentQuery,
            SupplyForge.Shipping.Infrastructure.ShipmentQueryService>();

        // B1: invoice generation service + ShipmentDispatched outbox consumer.
        services.AddScoped<SupplyForge.Finance.Infrastructure.Services.InvoiceGenerationService>();
        services.AddScoped<SupplyForge.Finance.Contracts.InvoiceGeneration.IInvoiceGenerationQuery,
            SupplyForge.Finance.Infrastructure.Services.InvoiceGenerationQueryService>();
        services.AddScoped<SupplyForge.Finance.Contracts.InvoiceGeneration.IInvoiceReconciliationQuery,
            SupplyForge.Finance.Infrastructure.Services.InvoiceReconciliationQueryService>();
        services.AddScoped<SupplyForge.Finance.Infrastructure.Services.ReconciliationJobService>();
        // B2 FIN-003: three-way matching service + cross-module query contracts.
        services.AddScoped<SupplyForge.Finance.Infrastructure.Services.ThreeWayMatchService>();
        services.AddScoped<SupplyForge.Procurement.Contracts.Receipt.IPurchaseOrderLineQuery,
            SupplyForge.Procurement.Infrastructure.PurchaseOrderLineQueryService>();
        services.AddScoped<SupplyForge.Inbound.Contracts.Receipt.IAcceptedQtyQuery,
            SupplyForge.Inbound.Infrastructure.Services.AcceptedQtyQueryService>();
        // B2 FIN-004: supplier invoice status lifecycle service.
        services.AddScoped<SupplyForge.Finance.Infrastructure.Services.SupplierInvoiceStatusService>();
        // B2 FIN-040: supplier balance and aging query service.
        services.AddScoped<SupplyForge.Finance.Infrastructure.Services.SupplierBalanceQueryService>();
        // B2 FIN-007: supplier credit/debit note service.
        services.AddScoped<SupplyForge.Finance.Infrastructure.Services.CreditNoteService>();
        // B2 FIN-010…014: supplier payment service.
        services.AddScoped<SupplyForge.Finance.Infrastructure.Services.SupplierPaymentService>();
        // FIN-030: customer payment service (AR record/reverse; allocation pending FIN-020).
        services.AddScoped<SupplyForge.Finance.Infrastructure.Services.CustomerPaymentService>();
        services.AddScoped<SupplyForge.Finance.Infrastructure.Services.CustomerCreditNoteService>();
        // FIN-HTTP INC1 (B-12 Option B): AR invoice read query (FIN-020/022).
        services.AddScoped<SupplyForge.Finance.Contracts.CustomerInvoice.ICustomerInvoiceQuery,
            SupplyForge.Finance.Infrastructure.Services.CustomerInvoiceQueryService>();
        // FIN-HTTP INC3 (B-12 Option B): AR credit note read query (FIN-025).
        services.AddScoped<SupplyForge.Finance.Contracts.CustomerCreditNote.ICustomerCreditNoteQuery,
            SupplyForge.Finance.Infrastructure.Services.CustomerCreditNoteQueryService>();
        // INB-042: supplier-return expectation service + outbox consumer.
        services.AddScoped<SupplyForge.Finance.Infrastructure.Services.SupplierReturnExpectationService>();
        // MOD-11…15/FIN-041: authoritative credit exposure + atomic reserve/release.
        services.AddScoped<SupplyForge.Finance.Infrastructure.Services.CreditExposureService>();
        services.AddScoped<SupplyForge.Finance.Contracts.Credit.ICreditExposureQuery,
            SupplyForge.Finance.Infrastructure.Services.CreditExposureService>();
        services.AddScoped<SupplyForge.Finance.Contracts.Credit.IReserveCredit,
            SupplyForge.Finance.Infrastructure.Services.CreditExposureService>();
        services.AddScoped<SupplyForge.Finance.Contracts.Credit.IReleaseCredit,
            SupplyForge.Finance.Infrastructure.Services.CreditExposureService>();
        services.AddScoped<SupplyForge.Integrations.Infrastructure.Outbox.IOutboxConsumer,
            SupplyForge.Host.Integrations.SupplierReturnPostedConsumer>();
        services.AddScoped<SupplyForge.Integrations.Infrastructure.Outbox.IOutboxConsumer,
            SupplyForge.Host.Integrations.ShipmentDispatchedConsumer>();
        // SHIP-1 INC1: second ShipmentDispatched consumer (SHP-010 shipment
        // creation) — the dispatcher invokes every matching consumer.
        services.AddScoped<SupplyForge.Integrations.Infrastructure.Outbox.IOutboxConsumer,
            SupplyForge.Host.Integrations.ShippingDispatchedConsumer>();
        // SHIP-1 INC4: SHP-023 notify leg — broadcast notification on
        // ShipmentException outbox events.
        services.AddScoped<SupplyForge.Integrations.Infrastructure.Outbox.IOutboxConsumer,
            SupplyForge.Host.Integrations.ShipmentExceptionNotificationConsumer>();
        // INV-063: incoming projection maintenance from Procurement PO events
        // (open on Send, clear on Cancel, adjust expected date on revision).
        services.AddScoped<SupplyForge.Integrations.Infrastructure.Outbox.IOutboxConsumer,
            SupplyForge.Inventory.Infrastructure.Consumers.PurchaseOrderSentConsumer>();
        services.AddScoped<SupplyForge.Integrations.Infrastructure.Outbox.IOutboxConsumer,
            SupplyForge.Inventory.Infrastructure.Consumers.PurchaseOrderCancelledConsumer>();
        services.AddScoped<SupplyForge.Integrations.Infrastructure.Outbox.IOutboxConsumer,
            SupplyForge.Inventory.Infrastructure.Consumers.PurchaseOrderExpectedDateRevisedConsumer>();
        // PRC-060: PO promised-vs-actual reporting comparison (dates, qty, quoted vs invoiced price).
        services.AddScoped<SupplyForge.Integrations.Infrastructure.Outbox.IOutboxConsumer,
            SupplyForge.Reporting.Infrastructure.Consumers.PurchaseOrderComparisonConsumer>();
        // A1-5 MD-042: real location deactivation guard (Inventory checks StockBalance).
        services.AddScoped<SupplyForge.MasterData.Contracts.Location.ILocationDeactivationGuard,
            SupplyForge.Inventory.Infrastructure.Location.LocationDeactivationGuard>();
        // A1-5 Increment 2: warehouse branch resolver for cross-branch validation.
        services.AddScoped<SupplyForge.MasterData.Contracts.Warehouse.IWarehouseBranchResolver,
            SupplyForge.MasterData.Infrastructure.Warehouse.WarehouseBranchResolver>();
        // SAL-044: warehouses of the selling branch for confirm-time selection.
        services.AddScoped<SupplyForge.MasterData.Contracts.Warehouse.IWarehouseQuery,
            SupplyForge.MasterData.Infrastructure.Warehouse.WarehouseQuery>();

        // A1-8: availability query (INV-100)
        services.AddScoped<SupplyForge.Inventory.Infrastructure.AvailabilityCalculator>();
        services.AddScoped<SupplyForge.Inventory.Contracts.Availability.IAvailabilityQueryService,
            SupplyForge.Inventory.Infrastructure.AvailabilityQueryService>();
        // A1-8: replenishment (INV-060, INV-061)
        services.AddScoped<SupplyForge.Inventory.Infrastructure.ReplenishmentService>();
        // A1-12: stock reconciliation (INV-011)
        services.AddScoped<SupplyForge.Inventory.Contracts.Reconciliation.IStockReconciliationService,
            SupplyForge.Inventory.Infrastructure.StockReconciliationService>();
        // A1-13: movement history (INV-013)
        services.AddScoped<SupplyForge.Inventory.Contracts.History.IStockMovementHistoryService,
            SupplyForge.Inventory.Infrastructure.StockMovementHistoryService>();
        // A1-8: replenishment worker (INV-060, INV-061, PLT-071).
        var replenishmentOptions = configuration.GetSection(ReplenishmentOptions.SectionName)
            .Get<ReplenishmentOptions>() ?? new ReplenishmentOptions();
        replenishmentOptions.Validate();
        services.AddSingleton(replenishmentOptions);
        services.AddHostedService<SupplyForge.Host.Integrations.ReplenishmentWorker>();
        services.AddHostedService<SupplyForge.Host.Integrations.ReconciliationWorker>();
        // INV-011: periodic stock reconciliation worker (default hourly;
        // delay-first loop, so test hosts are unaffected unless configured).
        var stockReconciliationOptions = configuration.GetSection(StockReconciliationOptions.SectionName)
            .Get<StockReconciliationOptions>() ?? new StockReconciliationOptions();
        stockReconciliationOptions.Validate();
        services.AddSingleton(stockReconciliationOptions);
        services.AddHostedService<SupplyForge.Host.Integrations.StockReconciliationWorker>();

        // A1-4 Part 2 (BRN-010, Q-C/Q-D/Q-E): branch scope. The scoped holder
        // carries the per-request scope; ICurrentBranchScope resolves to
        // holder.Scope so every scoped service (including MasterDataDbContext)
        // sees the current scope. The default, before the middleware sets it,
        // is the fail-closed NoBranchScope. The request scope is resolved from
        // the caller's UserBranchScope rows plus the company-wide rule;
        // unauthenticated/no-rows fail closed (Q-E). The system scope exists
        // only for seed/migration/background jobs and is never produced from
        // HTTP. Q-C: the IsCompanyWide column on platform.User is pending owner
        // approval (migration file only) — until then the company-wide rule is
        // always false.
        services.AddScoped<BranchScopeHolder>();
        services.AddScoped<ICurrentBranchScope>(sp => sp.GetRequiredService<BranchScopeHolder>().Scope);
        services.AddScoped<IBranchScopeProvider, BranchScopeProvider>();
        services.AddScoped<IBranchScopeResolver, HttpBranchScopeResolver>();

        // A1-9: admin user lifecycle (MD-004, BRN-009, BRN-010, PLT-ROLE-3)
        services.AddScoped<SupplyForge.PlatformCore.Infrastructure.Services.UserService>();
        // A1-10: central branch guard (BRN-011…014)
        services.AddScoped<SupplyForge.PlatformCore.Contracts.Security.IBranchGuard,
            SupplyForge.PlatformCore.Infrastructure.Services.BranchGuard>();

        // ADR-003 (A0-6, extended by A1-1): the ambient session joins every
        // module DbContext on one shared connection/transaction. Host owns the
        // implementation and the enlistment list because it is the only
        // project referencing the module DbContexts (MOD-1 acyclic graph).
        services.AddScoped<SupplyForge.Shared.Data.IDbSessionFactory>(sp => new Data.AmbientDbSessionFactory(
            sp.GetRequiredService<PlatformCoreDbContext>(),
            sp.GetRequiredService<SupplyForge.Integrations.Infrastructure.Data.IntegrationsDbContext>(),
            sp.GetRequiredService<SupplyForge.MasterData.Infrastructure.Data.MasterDataDbContext>(),
            sp.GetRequiredService<SupplyForge.Inventory.Infrastructure.Data.InventoryDbContext>(),
            sp.GetRequiredService<SupplyForge.Procurement.Infrastructure.Data.ProcurementDbContext>(),
            sp.GetRequiredService<SupplyForge.Finance.Infrastructure.Data.FinanceDbContext>(),
            sp.GetRequiredService<SupplyForge.Inbound.Infrastructure.Data.InboundDbContext>(),
            sp.GetRequiredService<SupplyForge.Sales.Infrastructure.Data.SalesDbContext>(),
            sp.GetRequiredService<SupplyForge.Shipping.Infrastructure.Data.ShippingDbContext>(),
            sp.GetRequiredService<SupplyForge.Fulfillment.Infrastructure.Data.FulfillmentDbContext>()));

        // SEC-10 / ADR-004 / ADR-006: standard JWT Bearer handler, HS256 only,
        // explicit 2-minute clock skew.
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.TokenValidationParameters = JwtAuthDefaults.CreateValidationParameters(
                    jwtSecret, jwtIssuer, jwtAudience);
            })
            // B4-4: ApiKey scheme (header X-Api-Key) registered next to JWT
            // Bearer. Authenticates Integration Client callers via the existing
            // ApiKeyService.AuthenticateAsync; never the default scheme.
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>("ApiKey", _ => { });

        // PLT-022 / SEC-10: fail-closed FallbackPolicy (no metadata) and
        // DefaultPolicy (bare RequireAuthorization); named perm:* / create-user
        // policies; explicit AllowAnonymous only on intentionally public endpoints.
        services.AddSupplyForgeAuthorization();

        // SEC-04 / PLT-012 (A0-2): built-in RateLimiting middleware guarding
        // login/refresh with two windows (IP + account). In-memory per
        // instance (MOD-8: no Redis). RejectionStatusCode defaults to 503 in
        // the framework, so 429 is set explicitly here.
        var rateLimitOptions = AuthRateLimitOptions.Bind(configuration);
        services.AddSingleton(_ => new AuthRateLimiterPolicy(rateLimitOptions));
        services.AddRateLimiter();
        services.AddOptions<RateLimiterOptions>()
            .Configure<AuthRateLimiterPolicy>((options, policy) =>
            {
                options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                options.AddPolicy(AuthRateLimiterPolicy.PolicyName, policy);
            });

        if (rateLimitOptions.EnableForwardedHeaders)
        {
            services.Configure<ForwardedHeadersOptions>(options =>
            {
                options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
                options.ForwardLimit = rateLimitOptions.ForwardLimit;
                options.KnownProxies.Clear();
                options.KnownIPNetworks.Clear();
                foreach (var proxy in rateLimitOptions.TrustedProxies)
                {
                    var address = IPAddress.Parse(proxy); // validated by AuthRateLimitOptions.Validate
                    options.KnownProxies.Add(address);
                    // Kestrel reports IPv4 peers on dual-stack sockets as
                    // ::ffff:x.y.z.w; IPAddress.Equals does not equate the two
                    // forms, so trust both representations.
                    if (address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        options.KnownProxies.Add(address.MapToIPv6());
                    }
                    else if (address.IsIPv4MappedToIPv6)
                    {
                        options.KnownProxies.Add(address.MapToIPv4());
                    }
                }
            });
        }

        services.AddCurrentUserAdapter();
        return services;
    }
}

// A1-10: current user + correlation id providers for stock movement auditing.
public static class CurrentUserAdapterRegistration
{
    public static IServiceCollection AddCurrentUserAdapter(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.AddScoped<ICurrentUser, HttpCurrentUser>();
        services.AddScoped<ICorrelationIdProvider, HttpCorrelationIdProvider>();
        return services;
    }
}
