using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Contracts.Credit;
using SupplyForge.Fulfillment.Contracts;
using SupplyForge.Inventory.Contracts.Availability;
using SupplyForge.Inventory.Contracts.Reservation;
using SupplyForge.MasterData.Contracts.Customer;
using SupplyForge.MasterData.Contracts.Product;
using SupplyForge.MasterData.Contracts.Tax;
using SupplyForge.MasterData.Contracts.Warehouse;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Sales.Contracts;
using SupplyForge.Sales.Infrastructure.Data;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Sequencing;

namespace SupplyForge.Sales.Infrastructure;

/// <summary>
/// Command service for the Sales Order lifecycle (SAL-030, SAL-031, SAL-041,
/// SAL-042, SAL-044, SAL-052). Confirm atomically reserves credit (SAL-032/
/// SAL-060, MOD-12) and stock (SAL-041, D-14) in one ambient transaction;
/// SAL-044 chooses each line's warehouse inside the selling branch first.
/// Cancel — and the SAL-042 cancel-line option — releases credit and stock
/// in the same transaction (MOD-14, INV-025).
/// <para>
/// Pricing (SAL-020, SAL-023, FIN-CALC-05/06/09): the line unit price is a
/// snapshot of the product's configured default price (via
/// <c>IProductQuery</c>); tax is the configured rate (via <c>ITaxRateQuery</c>)
/// applied tax-exclusive on the net; each monetary component is rounded
/// half-away-from-zero to the base-currency scale (2) at line time. Line-level
/// discount is zero in P1 drafts — any non-zero discount needs OD-04 approval
/// before Confirm (SAL-022).
/// </para>
/// <para>
/// Every command runs inside one ambient transaction (ADR-003, MOD-TXN-01):
/// the Sales mutation, the idempotency claim and the audit write commit or roll
/// back together. Create is idempotent by <paramref name="idempotencyKey"/>: the
/// order id is derived deterministically from the key, so a replay with the same
/// key and payload returns the same id without a second insert (IDEM-03).
/// </para>
/// </summary>
public sealed class SalesOrderService : ISalesOrderStatusCommand
{
    private const decimal MoneyScale = 2m;
    private const string SequenceScope = "sales";
    private const string SequencePrefix = "SO";
    private const int SequencePadWidth = 6;

    private readonly SalesDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IIdempotencyStore _idempotency;
    private readonly IProductQuery _productQuery;
    private readonly ITaxRateQuery _taxRateQuery;
    private readonly ICustomerQuery _customerQuery;
    private readonly IBranchGuard _branchGuard;
    private readonly IAuditWriter _audit;
    private readonly IDbSessionFactory _sessionFactory;
    private readonly IReserveCredit _reserveCredit;
    private readonly IReleaseCredit _releaseCredit;
    private readonly IDocumentSequenceService _sequences;
    private readonly IWarehouseQuery? _warehouseQuery;
    private readonly IAvailabilityQueryService? _availability;
    private readonly IReservationCommand? _stockReservation;
    private readonly IFulfillmentQuery? _fulfillmentQuery;

    public SalesOrderService(
        SalesDbContext db,
        ICurrentUser currentUser,
        IIdempotencyStore idempotency,
        IProductQuery productQuery,
        ITaxRateQuery taxRateQuery,
        ICustomerQuery customerQuery,
        IBranchGuard branchGuard,
        IAuditWriter audit,
        IDbSessionFactory sessionFactory,
        IReserveCredit reserveCredit,
        IReleaseCredit releaseCredit,
        IDocumentSequenceService sequences,
        IWarehouseQuery? warehouseQuery = null,
        IAvailabilityQueryService? availability = null,
        IReservationCommand? stockReservation = null,
        IFulfillmentQuery? fulfillmentQuery = null)
    {
        _db = db;
        _currentUser = currentUser;
        _idempotency = idempotency;
        _productQuery = productQuery;
        _taxRateQuery = taxRateQuery;
        _customerQuery = customerQuery;
        _branchGuard = branchGuard;
        _audit = audit;
        _sessionFactory = sessionFactory;
        _reserveCredit = reserveCredit;
        _releaseCredit = releaseCredit;
        _sequences = sequences;
        _warehouseQuery = warehouseQuery;
        _availability = availability;
        _stockReservation = stockReservation;
        _fulfillmentQuery = fulfillmentQuery;
    }

    /// <summary>
    /// Creates a Draft Sales Order with its lines (SAL-030). The selling branch
    /// is the caller's branch (BRN-011); the customer must exist and be Active
    /// (SAL-001/SAL business rules); each line's price is snapshotted from the
    /// product default price (SAL-020) and taxed tax-exclusive (SAL-023).
    /// Idempotent by <paramref name="idempotencyKey"/>.
    /// </summary>
    public async Task<Guid> CreateDraftAsync(
        CreateSalesOrderCommand command,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        ValidateCommand(command);

        _branchGuard.RequireAccess(command.BranchId);

        CustomerDto? customer = await _customerQuery.GetCustomerAsync(command.CustomerId, ct);
        if (customer is null)
        {
            throw new InvalidOperationException(
                $"Customer {command.CustomerId} not found (SAL-001).");
        }

        // Resolve pricing inputs BEFORE the idempotency claim so a payload/hash
        // mismatch or missing master data fails without leaving a claim behind.
        var resolved = await ResolveLinesAsync(command.Lines, ct);

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey(idempotencyKey);
        string hash = ComputeCommandHash(command);
        Guid orderId = DeriveOrderId(key);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                bool exists = await _db.SalesOrders.AnyAsync(o => o.Id == orderId, ct);
                if (!exists)
                {
                    throw new InvalidOperationException(
                        "Idempotency replay found no sales order for the completed key (IDEM-03).");
                }
                await session.CommitAsync(ct);
                return orderId;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException(
                    "Idempotency payload mismatch on sales order create (IDEM-04).");

            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException(
                    "A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        var order = new SalesOrder
        {
            Id = orderId,
            OrderNumber = null,
            BranchId = command.BranchId,
            CustomerId = command.CustomerId,
            BillingAddressId = command.BillingAddressId,
            ShippingAddressId = command.ShippingAddressId,
            Terms = command.Terms,
            RequestedDelivery = command.RequestedDelivery,
            Notes = command.Notes,
            Status = SalesOrderStatus.Draft,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        foreach ((SalesOrderLineInput line, decimal unitPrice, decimal taxRate) in resolved)
        {
            order.Lines.Add(BuildLine(order.Id, line, unitPrice, taxRate));
        }

        _db.SalesOrders.Add(order);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            await session.RollbackAsync(ct);
            await _idempotency.ReleaseAsync(key, ct);
            throw new ConcurrencyConflictException(
                $"Sales order {order.Id} was modified concurrently; rejected (concurrency conflict).", ex);
        }

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "SalesOrderCreated",
            entityType: "SalesOrder",
            entityId: order.Id.ToString(),
            branchId: order.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _idempotency.CompleteAsync(key, null, ct);

        await session.CommitAsync(ct);
        return order.Id;
    }

    /// <summary>
    /// SAL-050 (before picking): replace the lines of a Draft order and re-price
    /// them from current master data. Only a Draft is editable; Confirm and later
    /// states are rejected. Idempotent by <paramref name="idempotencyKey"/>; the
    /// order RowVersion is advanced as an optimistic-concurrency backstop.
    /// </summary>
    public async Task UpdateDraftLinesAsync(
        Guid salesOrderId,
        IReadOnlyList<SalesOrderLineInput> lines,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        ValidateLines(lines);

        // Resolve pricing BEFORE the claim so missing master data fails cleanly.
        var resolved = await ResolveLinesAsync(lines, ct);

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey($"lines:{salesOrderId}", idempotencyKey);
        string hash = ComputeLinesHash(lines);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException(
                    "Idempotency payload mismatch on sales order line update (IDEM-04).");

            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException(
                    "A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        // Load ignoring the read filter so a foreign-branch order is found and
        // rejected by RequireAccess (BRN-011/012 → 404), not reported as missing.
        SalesOrder? order = await _db.SalesOrders
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(o => o.Id == salesOrderId, ct);
        if (order is null)
        {
            throw new InvalidOperationException("Sales order not found.");
        }

        _branchGuard.RequireAccess(order.BranchId);

        if (order.Status != SalesOrderStatus.Draft)
        {
            throw new InvalidOperationException(
                "Only Draft sales orders can be edited (SAL-050).");
        }

        // Replace lines via the DbSet (the order was loaded without its Lines
        // navigation, so no relationship fixup severs a required FK).
        var existing = await _db.SalesOrderLines
            .Where(l => l.SalesOrderId == order.Id)
            .ToListAsync(ct);
        _db.SalesOrderLines.RemoveRange(existing);
        foreach ((SalesOrderLineInput line, decimal unitPrice, decimal taxRate) in resolved)
        {
            _db.SalesOrderLines.Add(BuildLine(order.Id, line, unitPrice, taxRate));
        }

        order.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            await session.RollbackAsync(ct);
            await _idempotency.ReleaseAsync(key, ct);
            throw new ConcurrencyConflictException(
                $"Sales order {order.Id} was modified concurrently; rejected (concurrency conflict).", ex);
        }

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "SalesOrderLinesUpdated",
            entityType: "SalesOrder",
            entityId: order.Id.ToString(),
            branchId: order.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Confirms a Draft Sales Order (SAL-031, SAL-032, SAL-060). Preconditions
    /// (SAL-032): the order must have valid lines, an address, and an Active
    /// customer. The credit gate (SAL-060, MOD-12) reserves credit atomically at
    /// commit via <see cref="IReserveCredit"/>; a decline blocks confirmation.
    /// On success the order's <see cref="SalesOrder.ConfirmedAt"/> is set once
    /// (immutable thereafter — FIFO, SAL-041), an order number is allocated
    /// (PLT-073a), and the status becomes Confirmed. Idempotent by
    /// <paramref name="idempotencyKey"/>.
    /// <para>
    /// Stock reservation (SAL-041) runs in the SAME ambient transaction as the
    /// credit reservation (MOD-12): SAL-044 picks each line's warehouse, then
    /// <see cref="IReservationCommand"/> reserves per line with FIFO priority =
    /// <see cref="SalesOrder.ConfirmedAt"/> (set just before). Partial fulfilment
    /// backorders the remainder and the order still confirms (INV-023/SAL-042;
    /// ship-partial needs Fulfillment and is not offered). When reservation is
    /// disabled the confirm fails closed with a domain error (agent default).
    /// The credit override (SAL-061, OD-05/ADR-019) remains NOT wired.
    /// </para>
    /// </summary>
    public async Task ConfirmAsync(Guid salesOrderId, string idempotencyKey, CancellationToken ct = default)
    {
        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey($"confirm:{salesOrderId}", idempotencyKey);
        string hash = "confirm";

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException(
                    "Idempotency payload mismatch on sales order confirm (IDEM-04).");

            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException(
                    "A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        // Load ignoring the read filter so a foreign-branch order is found and
        // rejected by RequireAccess (BRN-011/012 → 404), not reported as missing.
        SalesOrder? order = await _db.SalesOrders
            .IgnoreQueryFilters()
            .Include(o => o.Lines)
            .FirstOrDefaultAsync(o => o.Id == salesOrderId, ct);
        if (order is null)
        {
            throw new InvalidOperationException("Sales order not found.");
        }

        _branchGuard.RequireAccess(order.BranchId);

        if (order.Status != SalesOrderStatus.Draft)
        {
            throw new InvalidOperationException(
                "Only Draft sales orders can be confirmed (SAL-031).");
        }

        // SAL-032 preconditions: valid lines + an address.
        if (order.Lines.Count == 0)
        {
            throw new InvalidOperationException(
                "A sales order must have at least one line to confirm (SAL-032).");
        }
        if (order.BillingAddressId is null && order.ShippingAddressId is null)
        {
            throw new InvalidOperationException(
                "A sales order must have an address to confirm (SAL-032).");
        }

        // SAL-032 / SAL business rules: the customer must exist and be Active
        // (Blocked / On Hold customers cannot confirm).
        CustomerDto? customer = await _customerQuery.GetCustomerAsync(order.CustomerId, ct);
        if (customer is null)
        {
            throw new InvalidOperationException(
                $"Customer {order.CustomerId} not found (SAL-032).");
        }
        if (!string.Equals(customer.Status, "Active", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Customer {order.CustomerId} is not Active and cannot confirm (SAL-032 business rules).");
        }

        // SAL-060 (MOD-12): atomic credit reservation at commit. A decline blocks.
        decimal total = order.Lines.Sum(l => l.TotalAmount);
        string creditKey = $"credit:{salesOrderId}:{idempotencyKey}";
        SupplyForge.Finance.Contracts.Credit.ReservationResultDto credit = await _reserveCredit.ReserveAsync(
            order.CustomerId, order.Id, total, Guid.NewGuid(), creditKey, ct);
        if (!credit.Succeeded)
        {
            throw new InvalidOperationException(
                $"Credit reservation declined: {credit.RejectionReason} (SAL-060).");
        }

        // SAL-044: choose the warehouse per line inside the selling branch and
        // persist the choice on the line. Selection is read-only; a failure
        // here rolls the credit reservation back with the ambient transaction.
        foreach (SalesOrderLine line in order.Lines)
        {
            line.WarehouseId = await SelectWarehouseAsync(line.ProductId, order.BranchId, ct);
        }

        // SAL-024/SAL-031: prices are already frozen at draft; set ConfirmedAt once.
        // It is also the FIFO priority of the stock reservation (INV-022, D-14 §3).
        order.ConfirmedAt = DateTimeOffset.UtcNow;

        // SAL-041 (MOD-12): reserve stock per line in this same ambient TXN. Any
        // failure (including reservation disabled) rolls the credit reservation,
        // the SAL-044 choices and the order update back together.
        await ReserveStockAsync(order, idempotencyKey, ct);

        order.OrderNumber = await _sequences.NextAsync(SequenceScope, SequencePrefix, SequencePadWidth, ct);
        order.Status = SalesOrderStatus.Confirmed;
        order.UpdatedAt = DateTimeOffset.UtcNow;

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            await session.RollbackAsync(ct);
            await _idempotency.ReleaseAsync(key, ct);
            throw new ConcurrencyConflictException(
                $"Sales order {order.Id} was modified concurrently; rejected (concurrency conflict).", ex);
        }

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "SalesOrderConfirmed",
            entityType: "SalesOrder",
            entityId: order.Id.ToString(),
            branchId: order.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Cancels a Confirmed Sales Order with a reason (SAL-052). The credit
    /// reservation is released atomically (MOD-14, <see cref="IReleaseCredit"/>);
    /// the status becomes Cancelled. <see cref="SalesOrder.ConfirmedAt"/> is kept
    /// (immutable — the order was confirmed then cancelled). Idempotent by
    /// <paramref name="idempotencyKey"/>.
    /// <para>
    /// The stock reservation is released in the same transaction (INV-025);
    /// freed capacity re-allocates to the oldest pending demand (§3a).
    /// Fulfillment cancellation and the invoiced → credit-note path (FIN)
    /// remain NOT wired — blocked on the missing Fulfillment module /
    /// CustomerInvoice (ADR-013). See docs/SALES-CONFIRM-DECISION-BRIEF.md.
    /// </para>
    /// </summary>
    public async Task CancelAsync(Guid salesOrderId, string reason, string idempotencyKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ArgumentException("A cancellation reason is required (SAL-052).", nameof(reason));
        }

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey($"cancel:{salesOrderId}", idempotencyKey);
        string hash = $"cancel:{reason}";

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException(
                    "Idempotency payload mismatch on sales order cancel (IDEM-04).");

            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException(
                    "A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        SalesOrder? order = await _db.SalesOrders
            .IgnoreQueryFilters()
            .Include(o => o.Lines)
            .FirstOrDefaultAsync(o => o.Id == salesOrderId, ct);
        if (order is null)
        {
            throw new InvalidOperationException("Sales order not found.");
        }

        _branchGuard.RequireAccess(order.BranchId);

        // SAL-051: once picking has started, cancel needs warehouse
        // confirmation through Fulfillment (FUL-040 returns picked goods).
        await EnsureNoPickingStartedAsync(order, ct);

        // In Fulfillment reaches here only when picking has NOT started (the
        // SAL-051 guard above passed) — e.g. after a FUL-040 fulfillment
        // cancel released the warehouse work — so cancellation may proceed.
        if (order.Status is not (SalesOrderStatus.Confirmed or SalesOrderStatus.InFulfillment))
        {
            throw new InvalidOperationException(
                "Only a Confirmed sales order can be cancelled (SAL-052).");
        }

        // SAL-052 (MOD-14): release the credit reservation atomically.
        decimal total = order.Lines.Sum(l => l.TotalAmount);
        string creditKey = $"credit-release:{salesOrderId}:{idempotencyKey}";
        await _releaseCredit.ReleaseAsync(
            order.CustomerId, order.Id, total, Guid.NewGuid(), creditKey, ct);

        // SAL-052 (INV-025): release the stock reservation in the same TXN.
        await ReleaseStockAsync(order.Id, idempotencyKey, ct);

        order.Status = SalesOrderStatus.Cancelled;
        order.UpdatedAt = DateTimeOffset.UtcNow;

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            await session.RollbackAsync(ct);
            await _idempotency.ReleaseAsync(key, ct);
            throw new ConcurrencyConflictException(
                $"Sales order {order.Id} was modified concurrently; rejected (concurrency conflict).", ex);
        }

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "SalesOrderCancelled",
            entityType: "SalesOrder",
            entityId: order.Id.ToString(),
            branchId: order.BranchId.ToString(),
            detailsJson: reason,
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    /// <summary>
    /// SAL-051 guard: fails closed once Fulfillment picking has started for
    /// the order, so Sales-side cancel/reduce can never strand picked goods.
    /// </summary>
    private async Task EnsureNoPickingStartedAsync(SalesOrder order, CancellationToken ct)
    {
        if (_fulfillmentQuery is not null &&
            await _fulfillmentQuery.HasPickingStartedAsync(order.Id, ct))
        {
            throw new InvalidOperationException(
                $"Sales order {order.Id} picking has already started; cancellation requires warehouse confirmation through Fulfillment (SAL-051/FUL-040).");
        }
    }

    /// <summary>
    /// Fulfillment-driven status advancement (SAL-031): Confirmed → In
    /// Fulfillment → Partially Shipped / Shipped. Joins the caller's ambient
    /// transaction (MOD-12) so pick/dispatch and the Sales status commit
    /// together. Re-advancing to the current status is a no-op success.
    /// </summary>
    public async Task AdvanceFulfillmentStatusAsync(
        Guid salesOrderId, string targetStatus, string idempotencyKey, CancellationToken ct = default)
    {
        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey($"fulfillment-status:{salesOrderId}:{targetStatus}", idempotencyKey);
        string hash = $"fulfillment-status:{salesOrderId}:{targetStatus}";

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException(
                    "Idempotency payload mismatch on fulfillment status advance (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException(
                    "A concurrent request is already processing this status advance (IDEM-05).");
        }

        SalesOrder? order = await _db.SalesOrders
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(o => o.Id == salesOrderId, ct);
        if (order is null)
        {
            throw new InvalidOperationException(
                $"Sales order {salesOrderId} was not found (SAL-031).");
        }

        _branchGuard.RequireAccess(order.BranchId);

        if (order.Status == targetStatus)
        {
            await _idempotency.CompleteAsync(key, null, ct);
            await session.CommitAsync(ct);
            return;
        }

        bool allowed = (order.Status, targetStatus) switch
        {
            (SalesOrderStatus.Confirmed, SalesOrderStatus.InFulfillment) => true,
            (SalesOrderStatus.InFulfillment, SalesOrderStatus.PartiallyShipped) => true,
            (SalesOrderStatus.InFulfillment, SalesOrderStatus.Shipped) => true,
            (SalesOrderStatus.PartiallyShipped, SalesOrderStatus.Shipped) => true,
            (SalesOrderStatus.PartiallyShipped, SalesOrderStatus.PartiallyShipped) => true,
            // SHIP-1 (SHP-031): Shipping advances Shipped → Delivered once
            // every shipment of the order is delivered.
            (SalesOrderStatus.Shipped, SalesOrderStatus.Delivered) => true,
            _ => false,
        };
        if (!allowed)
        {
            throw new InvalidOperationException(
                $"Sales order status '{order.Status}' cannot advance to '{targetStatus}' (SAL-031).");
        }

        order.Status = targetStatus;
        order.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            await session.RollbackAsync(ct);
            await _idempotency.ReleaseAsync(key, ct);
            throw new ConcurrencyConflictException(
                $"Sales order {order.Id} was modified concurrently; rejected (concurrency conflict).", ex);
        }

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "SalesOrderFulfillmentStatusAdvanced",
            entityType: "SalesOrder",
            entityId: order.Id.ToString(),
            branchId: order.BranchId.ToString(),
            detailsJson: targetStatus,
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    /// <summary>
    /// SAL-044 warehouse selection (agent default — owner review). The PRD rule
    /// is "customer default or best availability per company rule
    /// (configurable; default document warehouse)", but neither a customer
    /// default warehouse nor a document warehouse exists in the data model, so
    /// the deterministic in-branch rule is: among the selling branch's ACTIVE
    /// warehouses (enumerated in Code, Id order), pick the one with the
    /// greatest available quantity for the product; ties keep the earliest
    /// warehouse in that order. When every warehouse reports zero available
    /// the first active warehouse wins and the shortfall backorders there
    /// (SAL-042). No active warehouse in the selling branch is a domain error.
    /// </summary>
    private async Task<Guid> SelectWarehouseAsync(Guid productId, Guid sellingBranchId, CancellationToken ct)
    {
        if (_warehouseQuery is null || _availability is null)
        {
            throw new InvalidOperationException(
                "Warehouse selection is unavailable (SAL-044): confirmation requires the warehouse and availability queries.");
        }

        IReadOnlyList<WarehouseDto> warehouses =
            await _warehouseQuery.GetWarehousesByBranchAsync(sellingBranchId, ct);

        WarehouseDto? best = null;
        decimal bestAvailable = 0m;
        foreach (WarehouseDto warehouse in warehouses.Where(w => w.IsActive))
        {
            decimal available;
            try
            {
                AvailabilityResultDto availability =
                    await _availability.GetAvailabilityAsync(productId, warehouse.Id, ct);
                available = availability.Available;
            }
            catch (InvalidOperationException)
            {
                // Warehouse vanished or left caller scope between listing and
                // querying — it simply cannot win selection.
                continue;
            }

            if (best is null || available > bestAvailable)
            {
                best = warehouse;
                bestAvailable = available;
            }
        }

        return best?.Id ?? throw new InvalidOperationException(
            $"No active warehouse exists in selling branch {sellingBranchId} to fulfil this line (SAL-044).");
    }

    /// <summary>
    /// Cancels one line of a Confirmed order before picking (SAL-042 cancel-line
    /// option; SAL-050 before picking): releases that line's stock reservation
    /// (INV-025) and its credit share atomically (MOD-12/14), removes the line,
    /// and re-allocates freed capacity to the oldest pending demand (§3a).
    /// The last remaining line cannot be cancelled here — cancel the whole
    /// order instead (agent default). Reducing a retained line's quantity is
    /// not offered (no pre-existing endpoint; SAL-050 Draft-line edits happen
    /// before any reservation exists) — see docs/A3-PROGRESS.md.
    /// Idempotent by <paramref name="idempotencyKey"/>.
    /// </summary>
    public async Task CancelLineAsync(
        Guid salesOrderId, Guid salesOrderLineId, string idempotencyKey, CancellationToken ct = default)
    {
        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey($"cancel-line:{salesOrderId}", idempotencyKey);
        string hash = $"cancel-line:{salesOrderLineId}";

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException(
                    "Idempotency payload mismatch on sales order line cancel (IDEM-04).");

            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException(
                    "A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        SalesOrder? order = await _db.SalesOrders
            .IgnoreQueryFilters()
            .Include(o => o.Lines)
            .FirstOrDefaultAsync(o => o.Id == salesOrderId, ct);
        if (order is null)
        {
            throw new InvalidOperationException("Sales order not found.");
        }

        _branchGuard.RequireAccess(order.BranchId);

        // SAL-051: once picking has started, cancel needs warehouse
        // confirmation through Fulfillment (FUL-040 returns picked goods).
        await EnsureNoPickingStartedAsync(order, ct);

        if (order.Status is not (SalesOrderStatus.Confirmed or SalesOrderStatus.InFulfillment))
        {
            throw new InvalidOperationException(
                "Only a Confirmed sales order can have a line cancelled before picking (SAL-042/SAL-050).");
        }

        SalesOrderLine? line = order.Lines.SingleOrDefault(l => l.Id == salesOrderLineId);
        if (line is null)
        {
            throw new InvalidOperationException(
                $"Sales order line {salesOrderLineId} was not found on order {salesOrderId} (SAL-042).");
        }

        if (order.Lines.Count == 1)
        {
            throw new InvalidOperationException(
                "The last remaining line cannot be cancelled individually; cancel the whole order instead (SAL-052).");
        }

        // SAL-042 (INV-025): release this line's stock reservation first; a
        // disabled reservation service fails the whole command closed.
        await ReleaseStockLineAsync(order.Id, line.Id, idempotencyKey, ct);

        // Release this line's credit share (partial release, MOD-14).
        string creditKey = $"credit-release-line:{salesOrderId}:{line.Id}:{idempotencyKey}";
        await _releaseCredit.ReleaseAsync(
            order.CustomerId, order.Id, line.TotalAmount, Guid.NewGuid(), creditKey, ct);

        _db.SalesOrderLines.Remove(line);
        order.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            await session.RollbackAsync(ct);
            await _idempotency.ReleaseAsync(key, ct);
            throw new ConcurrencyConflictException(
                $"Sales order {order.Id} was modified concurrently; rejected (concurrency conflict).", ex);
        }

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "SalesOrderLineCancelled",
            entityType: "SalesOrder",
            entityId: order.Id.ToString(),
            branchId: order.BranchId.ToString(),
            detailsJson: line.Id.ToString(),
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    /// <summary>
    /// SAL-041: reserves every line of a just-confirmed order through the
    /// Inventory contract (warehouse already chosen per SAL-044), inside the
    /// caller's ambient transaction. Fails closed with a domain error when
    /// reservation is unavailable/disabled (agent default — unspecified by
    /// the PRD; never silently skip, WORK 4 of SAL-RESERVE-1).
    /// </summary>
    private async Task ReserveStockAsync(SalesOrder order, string idempotencyKey, CancellationToken ct)
    {
        if (_stockReservation is null || !_stockReservation.IsEnabled)
        {
            throw new InvalidOperationException(
                "Stock reservation is disabled (Inventory:Reservation:Enabled is false); " +
                "confirmation requires a stock reservation (SAL-041).");
        }

        var command = new ReserveCommand(
            order.Id,
            order.BranchId,
            order.ConfirmedAt!.Value,
            order.Lines.Select(l => new ReservationLineInput(
                l.Id, l.ProductId, l.WarehouseId!.Value, null, l.Qty)).ToList());

        // Pass the caller's key through: ReservationService scopes its claim by
        // (command, sales order, user) — embedding order/line ids here again
        // would overflow the 200-char platform IdempotencyKey.Key column.
        await _stockReservation.ReserveAsync(command, idempotencyKey, ct);
    }

    private async Task ReleaseStockAsync(Guid salesOrderId, string idempotencyKey, CancellationToken ct)
    {
        if (_stockReservation is null || !_stockReservation.IsEnabled)
        {
            throw new InvalidOperationException(
                "Stock reservation is disabled (Inventory:Reservation:Enabled is false); " +
                "cancellation requires releasing the stock reservation (SAL-052/INV-025).");
        }

        await _stockReservation.ReleaseAsync(salesOrderId, idempotencyKey, ct);
    }

    private async Task ReleaseStockLineAsync(
        Guid salesOrderId, Guid salesOrderLineId, string idempotencyKey, CancellationToken ct)
    {
        if (_stockReservation is null || !_stockReservation.IsEnabled)
        {
            throw new InvalidOperationException(
                "Stock reservation is disabled (Inventory:Reservation:Enabled is false); " +
                "line cancellation requires releasing the stock reservation (SAL-042/INV-025).");
        }

        await _stockReservation.ReleaseLineAsync(salesOrderId, salesOrderLineId, idempotencyKey, ct);
    }

    /// <summary>
    /// Resolves each line's unit price (product default, SAL-020) and tax rate
    /// (configured, SAL-023) through Master Data contracts. Throws if a product
    /// or tax rate is missing/inactive.
    /// </summary>
    private async Task<List<(SalesOrderLineInput Line, decimal UnitPrice, decimal TaxRate)>> ResolveLinesAsync(
        IReadOnlyList<SalesOrderLineInput> lines,
        CancellationToken ct)
    {
        var resolved = new List<(SalesOrderLineInput, decimal, decimal)>();
        foreach (SalesOrderLineInput line in lines)
        {
            ProductDto? product = await _productQuery.GetProductAsync(line.ProductId, ct);
            if (product is null)
            {
                throw new InvalidOperationException(
                    $"Product {line.ProductId} not found (SAL-020).");
            }

            decimal taxRate = 0m;
            if (line.TaxRateId is not null)
            {
                TaxRateDto? tax = await _taxRateQuery.GetTaxRateAsync(line.TaxRateId.Value, ct);
                if (tax is null)
                {
                    throw new InvalidOperationException(
                        $"Tax rate {line.TaxRateId} not found or inactive (SAL-023).");
                }
                taxRate = tax.Rate;
            }

            resolved.Add((line, product.DefaultPrice, taxRate));
        }

        return resolved;
    }

    /// <summary>
    /// FIN-CALC-06/09: (1) unit price × qty → gross; (2) line discount → net;
    /// (3) tax on net → tax amount; (4) store net and tax separately; total =
    /// net + tax. Each monetary component is rounded half-away-from-zero to the
    /// base-currency scale at line time; totals are the sum of rounded parts.
    /// </summary>
    private static SalesOrderLine BuildLine(
        Guid orderId,
        SalesOrderLineInput input,
        decimal unitPrice,
        decimal taxRate)
    {
        decimal gross = Round(input.Qty * unitPrice);
        decimal net = Round(gross - input.Discount);
        decimal tax = Round(net * taxRate / 100m);
        decimal total = net + tax;

        return new SalesOrderLine
        {
            Id = Guid.NewGuid(),
            SalesOrderId = orderId,
            ProductId = input.ProductId,
            Qty = input.Qty,
            Unit = input.Unit,
            UnitPrice = unitPrice,
            Discount = input.Discount,
            TaxRate = taxRate,
            NetAmount = net,
            TaxAmount = tax,
            TotalAmount = total,
        };
    }

    private static decimal Round(decimal value) =>
        Math.Round(value, (int)MoneyScale, MidpointRounding.AwayFromZero);

    private static void ValidateCommand(CreateSalesOrderCommand command)
    {
        if (command.BranchId == Guid.Empty)
        {
            throw new ArgumentException("Selling branch is required (SAL-030).", nameof(command));
        }
        if (command.CustomerId == Guid.Empty)
        {
            throw new ArgumentException("Customer is required (SAL-030).", nameof(command));
        }

        ValidateLines(command.Lines);
    }

    private static void ValidateLines(IReadOnlyList<SalesOrderLineInput> lines)
    {
        if (lines is null || lines.Count == 0)
        {
            throw new ArgumentException("At least one sales order line is required (SAL-030).");
        }

        int index = 0;
        foreach (SalesOrderLineInput line in lines)
        {
            if (line.ProductId == Guid.Empty)
            {
                throw new ArgumentException(
                    $"Sales order line {index} has an empty ProductId (SAL-030, DM-4).");
            }
            if (line.Qty <= 0m)
            {
                throw new ArgumentException(
                    $"Sales order line {index} quantity must be positive (SAL-030).");
            }
            if (string.IsNullOrWhiteSpace(line.Unit))
            {
                throw new ArgumentException(
                    $"Sales order line {index} unit is required (SAL-030).");
            }
            // SAL-022: any non-zero line discount needs OD-04 approval before
            // Confirm; a Draft must not carry one silently.
            if (line.Discount != 0m)
            {
                throw new ArgumentException(
                    $"Sales order line {index} non-zero discount requires OD-04 approval (SAL-022).");
            }
            index++;
        }
    }

    private string BuildKey(string idempotencyKey) => BuildKey("create", idempotencyKey);

    private string BuildKey(string commandType, string idempotencyKey)
    {
        string userId = _currentUser.UserId?.ToString() ?? "anonymous";
        return $"sales-order:{commandType}:{userId}:{idempotencyKey}";
    }

    /// <summary>
    /// Derives a stable order id from the idempotency key so a replay returns
    /// the same id without a second insert (IDEM-03).
    /// </summary>
    private static Guid DeriveOrderId(string key)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return new Guid(hash.AsSpan(0, 16));
    }

    private static string ComputeCommandHash(CreateSalesOrderCommand command)
    {
        var sb = new StringBuilder();
        sb.Append(command.BranchId).Append('|');
        sb.Append(command.CustomerId).Append('|');
        sb.Append(command.BillingAddressId?.ToString() ?? "").Append('|');
        sb.Append(command.ShippingAddressId?.ToString() ?? "").Append('|');
        sb.Append(command.Terms).Append('|');
        sb.Append(command.RequestedDelivery?.ToString("O") ?? "").Append('|');
        sb.Append(command.Notes).Append('|');
        AppendLines(sb, command.Lines);
        return Hash(sb.ToString());
    }

    private static string ComputeLinesHash(IReadOnlyList<SalesOrderLineInput> lines)
    {
        var sb = new StringBuilder();
        AppendLines(sb, lines);
        return Hash(sb.ToString());
    }

    private static void AppendLines(StringBuilder sb, IReadOnlyList<SalesOrderLineInput> lines)
    {
        foreach (SalesOrderLineInput line in lines)
        {
            sb.Append(line.ProductId).Append(',')
              .Append(line.Qty).Append(',')
              .Append(line.Unit).Append(',')
              .Append(line.Discount).Append(',')
              .Append(line.TaxRateId?.ToString() ?? "").Append(';');
        }
    }

    private static string Hash(string input)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(input);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}

/// <summary>
/// Command to create a Draft Sales Order (SAL-030).
/// </summary>
public sealed record CreateSalesOrderCommand(
    Guid BranchId,
    Guid CustomerId,
    Guid? BillingAddressId,
    Guid? ShippingAddressId,
    string? Terms,
    DateTimeOffset? RequestedDelivery,
    string? Notes,
    IReadOnlyList<SalesOrderLineInput> Lines);

/// <summary>
/// A single Sales Order line input (SAL-030). Qty must be positive; Discount is
/// zero in P1 drafts (SAL-022); TaxRateId is optional (zero tax when null).
/// </summary>
public sealed record SalesOrderLineInput(
    Guid ProductId,
    decimal Qty,
    string Unit,
    decimal Discount,
    Guid? TaxRateId);