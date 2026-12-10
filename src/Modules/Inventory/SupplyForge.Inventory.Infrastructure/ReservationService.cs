using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SupplyForge.Inventory.Contracts.Reservation;
using SupplyForge.Inventory.Domain;
using SupplyForge.Inventory.Infrastructure.Data;
using SupplyForge.MasterData.Contracts.Location;
using SupplyForge.MasterData.Contracts.Warehouse;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;

namespace SupplyForge.Inventory.Infrastructure;

/// <summary>
/// Reservation command service (INV-020…026, D-14). The <see cref="Reservation"/>
/// rows are the authoritative ledger; <c>StockBalance.Reserved</c> is a cache
/// maintained in the same ambient transaction under the same balance
/// <c>UPDLOCK,ROWLOCK,HOLDLOCK</c> as the stock change.
/// <para>
/// FIFO (INV-022): allocation is by <see cref="Reservation.Priority"/> (=
/// the confirmed Sales Order's <c>ConfirmedAt</c>), tie-broken by
/// <c>(SalesOrderId, SalesOrderLineId)</c>. A shortfall is persisted as a
/// <see cref="Backorder"/> (INV-023) — Inventory's stock-allocation pending-demand
/// ledger — and the <see cref="BackorderAllocator"/> satisfies the oldest pending
/// demand first on any later stock increase or release (§3a).
/// </para>
/// <para>
/// <b>Boundary (not invented):</b> the Sales-side backorder (customer order
/// management) is a separate downstream concern. Inventory reports the backordered
/// quantity to Sales via <see cref="ReservationResultDto"/> and, once Sales Confirm
/// exists, an outbox event. The <see cref="Backorder"/> ledger here is Inventory's
/// own allocation queue, so no cross-module read is required (MOD-4).
/// </para>
/// </summary>
public sealed class ReservationService : IReservationCommand
{
    // Translatable to SQL (IN) — Reservation.IsActive is a client method and cannot be translated.
    private static readonly ReservationStatus[] ActiveStatuses =
    {
        ReservationStatus.Unpicked,
        ReservationStatus.PartiallyPicked,
        ReservationStatus.Picked,
        ReservationStatus.PartiallyConsumed,
    };

    private const int MaxDeadlockRetries = 5;

    private readonly InventoryDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IIdempotencyStore _idempotency;
    private readonly IAuditWriter _audit;
    private readonly IDbSessionFactory _sessionFactory;
    private readonly IBranchGuard _branchGuard;
    private readonly IWarehouseBranchResolver _warehouseBranchResolver;
    private readonly ILocationQuery _locationQuery;
    private readonly StockMovementPoster _poster;
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly ICurrentBranchScope? _currentBranchScope;

    public ReservationService(
        InventoryDbContext db,
        ICurrentUser currentUser,
        IIdempotencyStore idempotency,
        IAuditWriter audit,
        IDbSessionFactory sessionFactory,
        IBranchGuard branchGuard,
        IWarehouseBranchResolver warehouseBranchResolver,
        ILocationQuery locationQuery,
        StockMovementPoster poster,
        IServiceScopeFactory? scopeFactory = null,
        ICurrentBranchScope? currentBranchScope = null)
    {
        _db = db;
        _currentUser = currentUser;
        _idempotency = idempotency;
        _audit = audit;
        _sessionFactory = sessionFactory;
        _branchGuard = branchGuard;
        _warehouseBranchResolver = warehouseBranchResolver;
        _locationQuery = locationQuery;
        _poster = poster;
        _scopeFactory = scopeFactory;
        _currentBranchScope = currentBranchScope;
    }

    /// <summary>
    /// Reserves stock for a confirmed Sales Order (INV-020…023). Each line's
    /// available = OnHand − Reserved at its balance; older pending backorders are
    /// satisfied first (FIFO, INV-022), then this request; any shortfall is
    /// persisted as a <see cref="Backorder"/> (INV-023). Idempotent by
    /// <paramref name="idempotencyKey"/>; a 1205 deadlock retries the whole
    /// transaction in a fresh ambient session (D-14 §6).
    /// </summary>
    public Task<ReservationResultDto> ReserveAsync(
        ReserveCommand command,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        // D-14 §6: on a 1205 the ambient TXN is already rolled back, so the
        // retry replays the WHOLE operation in a fresh scope (fresh
        // DbContexts — reuse would replay against stale tracked entities)
        // with the same idempotency key. Without a scope factory (manual
        // construction in unit tests) the retry replays on this instance.
        if (_scopeFactory is null)
        {
            return RunWithDeadlockRetryAsync(token => ReserveOnceAsync(command, idempotencyKey, token), ct);
        }

        // Attempt 0 runs in the ambient scope (happy-path semantics unchanged);
        // only a genuine 1205 replay runs fresh-scope, where the victim
        // context's tracked entities must not be reused (D-14 §6).
        return DeadlockRetry.RunAsync(async (attempt, token) =>
        {
            if (attempt == 0)
            {
                return await ReserveOnceAsync(command, idempotencyKey, token);
            }

            using var scope = _scopeFactory.CreateScope();
            // Fresh scope = fresh BranchScopeHolder (fail-closed by default):
            // carry the caller's scope across so branch checks see the same world.
            BranchScopePropagation.Apply(scope.ServiceProvider, _currentBranchScope);
            var self = scope.ServiceProvider.GetRequiredService<ReservationService>();
            return await self.ReserveOnceAsync(command, idempotencyKey, token);
        }, IsDeadlock, MaxDeadlockRetries, ct);
    }

    private async Task<ReservationResultDto> ReserveOnceAsync(
        ReserveCommand command,
        string idempotencyKey,
        CancellationToken ct)
    {
        Validate(command);

        // Same-branch default (D-14): the caller must access each stock warehouse's branch.
        foreach (ReservationLineInput line in command.Lines)
        {
            Guid? stockBranch = await _warehouseBranchResolver.GetBranchIdAsync(line.WarehouseId, ct);
            if (stockBranch is null)
            {
                throw new BranchNotFoundException($"Warehouse {line.WarehouseId} not found (BRN-012).");
            }
            _branchGuard.RequireAccess(stockBranch.Value);
        }

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("reserve", command.SalesOrderId, idempotencyKey);
        string hash = ComputeHash(command);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return DeserializeReplay(claim.ResponseSnapshotJson, command);

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on reservation (IDEM-04).");

            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException(
                    "A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        var results = new List<ReservationLineResultDto>(command.Lines.Count);
        foreach (ReservationLineInput line in command.Lines.OrderBy(l => l.ProductId)
            .ThenBy(l => l.WarehouseId).ThenBy(l => l.LocationId ?? Guid.Empty))
        {
            results.Add(await ReserveLineAsync(command, line, ct));
        }

        var result = new ReservationResultDto(command.SalesOrderId, results);

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "StockReserved",
            entityType: "SalesOrder",
            entityId: command.SalesOrderId.ToString(),
            branchId: command.SellingBranchId.ToString(),
            detailsJson: null,
            ct);

        await _idempotency.CompleteAsync(key, JsonSerializer.Serialize(result), ct);
        await _db.SaveChangesAsync(ct);
        await session.CommitAsync(ct);
        return result;
    }

    private async Task<ReservationLineResultDto> ReserveLineAsync(
        ReserveCommand command,
        ReservationLineInput line,
        CancellationToken ct)
    {
        // Lock the balance(s) for this line (sorted) and hold them for the TXN.
        List<StockBalance> balances = await LockBalancesAsync(line.ProductId, line.WarehouseId, line.LocationId, ct);

        // FIFO (INV-022, §3a): satisfy older pending backorders with any available
        // stock BEFORE this request, so a newer request can never jump ahead.
        await BackorderAllocator.AllocateAsync(_db, _locationQuery, line.ProductId, line.WarehouseId, ct);

        StockBalance? balance = await SelectTargetAsync(balances, line.LocationId, ct);
        if (balance is null)
        {
            // Fail-closed: no eligible balance ⇒ available 0 ⇒ fully backordered (INV-020, D-14 §5).
            AddBackorder(command, line, line.Qty);
            return new ReservationLineResultDto(line.SalesOrderLineId, line.ProductId, line.WarehouseId, line.LocationId ?? Guid.Empty, 0m, line.Qty);
        }

        decimal available = balance.OnHand - balance.Reserved;
        decimal reservedQty = available > 0m ? Math.Min(available, line.Qty) : 0m;
        decimal backordered = line.Qty - reservedQty;

        if (reservedQty > 0m)
        {
            balance.Reserved += reservedQty;
            balance.UpdatedAt = DateTimeOffset.UtcNow;

            _db.Reservations.Add(new Reservation
            {
                Id = Guid.NewGuid(),
                SalesOrderId = command.SalesOrderId,
                SalesOrderLineId = line.SalesOrderLineId,
                ProductId = line.ProductId,
                WarehouseId = line.WarehouseId,
                LocationId = balance.LocationId,
                SellingBranchId = command.SellingBranchId,
                Qty = reservedQty,
                Status = ReservationStatus.Unpicked,
                Priority = command.Priority,
                CreatedAt = DateTimeOffset.UtcNow,
            });
        }

        if (backordered > 0m)
        {
            AddBackorder(command, line, backordered);
        }

        return new ReservationLineResultDto(line.SalesOrderLineId, line.ProductId, line.WarehouseId, balance.LocationId, reservedQty, backordered);
    }

    private void AddBackorder(ReserveCommand command, ReservationLineInput line, decimal qty)
    {
        _db.Backorders.Add(new Backorder
        {
            Id = Guid.NewGuid(),
            SalesOrderId = command.SalesOrderId,
            SalesOrderLineId = line.SalesOrderLineId,
            SellingBranchId = command.SellingBranchId,
            ProductId = line.ProductId,
            WarehouseId = line.WarehouseId,
            LocationId = line.LocationId,
            Qty = qty,
            AllocatedQty = 0m,
            Status = BackorderStatus.Pending,
            Priority = command.Priority,
            CreatedAt = DateTimeOffset.UtcNow,
        });
    }

    /// <summary>Real implementation — only registered when the D-14 flag is ON.</summary>
    public bool IsEnabled => true;

    /// <summary>
    /// Releases all active reservations for a Sales Order (INV-025) — on cancel or
    /// quantity reduction — cancels that order's pending backorders, and re-allocates
    /// the released capacity to the oldest pending demand (BackorderAllocator, §3a)
    /// in the same ambient transaction. Idempotent by <paramref name="idempotencyKey"/>.
    /// </summary>
    public Task ReleaseAsync(Guid salesOrderId, string idempotencyKey, CancellationToken ct = default)
    {
        if (_scopeFactory is null)
        {
            return RunWithDeadlockRetryAsync(token => ReleaseOnceAsync(salesOrderId, idempotencyKey, token), ct);
        }

        // Attempt 0 runs in the ambient scope (happy-path semantics unchanged);
        // only a genuine 1205 replay runs fresh-scope, where the victim
        // context's tracked entities must not be reused (D-14 §6).
        return DeadlockRetry.RunAsync(async (attempt, token) =>
        {
            if (attempt == 0)
            {
                await ReleaseOnceAsync(salesOrderId, idempotencyKey, token);
                return;
            }

            using var scope = _scopeFactory.CreateScope();
            // Fresh scope = fresh BranchScopeHolder (fail-closed by default):
            // carry the caller's scope across so branch checks see the same world.
            BranchScopePropagation.Apply(scope.ServiceProvider, _currentBranchScope);
            var self = scope.ServiceProvider.GetRequiredService<ReservationService>();
            await self.ReleaseOnceAsync(salesOrderId, idempotencyKey, token);
        }, IsDeadlock, MaxDeadlockRetries, ct);
    }

    /// <summary>
    /// Releases one line's active reservations (INV-025, SAL-042 cancel-line):
    /// cancels that line's pending backorder and re-allocates the freed
    /// capacity to the oldest pending demand (BackorderAllocator, §3a) in the
    /// same ambient transaction. Other lines keep their reservations.
    /// Idempotent by <paramref name="idempotencyKey"/>.
    /// </summary>
    public Task ReleaseLineAsync(
        Guid salesOrderId, Guid salesOrderLineId, string idempotencyKey, CancellationToken ct = default)
    {
        if (_scopeFactory is null)
        {
            return RunWithDeadlockRetryAsync(
                token => ReleaseOnceAsync(salesOrderId, idempotencyKey, token, salesOrderLineId), ct);
        }

        // Attempt 0 runs in the ambient scope (happy-path semantics unchanged);
        // only a genuine 1205 replay runs fresh-scope, where the victim
        // context's tracked entities must not be reused (D-14 §6).
        return DeadlockRetry.RunAsync(async (attempt, token) =>
        {
            if (attempt == 0)
            {
                await ReleaseOnceAsync(salesOrderId, idempotencyKey, token, salesOrderLineId);
                return;
            }

            using var scope = _scopeFactory.CreateScope();
            // Fresh scope = fresh BranchScopeHolder (fail-closed by default):
            // carry the caller's scope across so branch checks see the same world.
            BranchScopePropagation.Apply(scope.ServiceProvider, _currentBranchScope);
            var self = scope.ServiceProvider.GetRequiredService<ReservationService>();
            await self.ReleaseOnceAsync(salesOrderId, idempotencyKey, token, salesOrderLineId);
        }, IsDeadlock, MaxDeadlockRetries, ct);
    }

    private async Task ReleaseOnceAsync(
        Guid salesOrderId, string idempotencyKey, CancellationToken ct, Guid? salesOrderLineId = null)
    {
        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        // Whole-order release keeps its historical key/hash ("release"); the
        // per-line variant scopes the claim to (order, line) via the segment.
        string segment = salesOrderLineId is null ? "release" : $"release-line:{salesOrderLineId}";
        string key = BuildKey(segment, salesOrderId, idempotencyKey);
        string hash = segment;

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on reservation release (IDEM-04).");

            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException(
                    "A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        List<Reservation> active = await _db.Reservations
            .Where(r => r.SalesOrderId == salesOrderId && ActiveStatuses.Contains(r.Status)
                && (salesOrderLineId == null || r.SalesOrderLineId == salesOrderLineId))
            .ToListAsync(ct);

        var affected = new List<(Guid ProductId, Guid WarehouseId)>();
        foreach (Reservation reservation in active)
        {
            StockBalance? balance = await LockBalanceAsync(
                reservation.ProductId, reservation.WarehouseId, reservation.LocationId, ct);
            if (balance is not null)
            {
                balance.Reserved = Math.Max(0m, balance.Reserved - reservation.Qty);
                balance.UpdatedAt = DateTimeOffset.UtcNow;
                affected.Add((reservation.ProductId, reservation.WarehouseId));
            }
            reservation.Status = ReservationStatus.Released;
        }

        // The released order's own pending backorders are cancelled (demand gone).
        List<Backorder> ownBackorders = await _db.Backorders
            .Where(b => b.SalesOrderId == salesOrderId && b.Status == BackorderStatus.Pending
                && (salesOrderLineId == null || b.SalesOrderLineId == salesOrderLineId))
            .ToListAsync(ct);
        foreach (Backorder backorder in ownBackorders)
        {
            backorder.Status = BackorderStatus.Cancelled;
            backorder.UpdatedAt = DateTimeOffset.UtcNow;
        }

        // Re-allocate released capacity to the oldest OTHER pending demand (§3a).
        foreach (var key2 in affected.Distinct())
        {
            await BackorderAllocator.AllocateAsync(_db, _locationQuery, key2.ProductId, key2.WarehouseId, ct);
        }

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "StockReservationReleased",
            entityType: "SalesOrder",
            entityId: salesOrderId.ToString(),
            branchId: null,
            detailsJson: salesOrderLineId?.ToString(),
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await _db.SaveChangesAsync(ct);
        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Consumes picked-reserved quantity on dispatch (INV-026): reduces both the
    /// Staging on-hand and the reservation in the same transaction, posting an Issue
    /// movement. Idempotent by <paramref name="idempotencyKey"/>; a 1205 deadlock
    /// retries the whole transaction in a fresh ambient session (D-14 §6).
    /// </summary>
    public Task ConsumeAsync(Guid salesOrderId, string idempotencyKey, CancellationToken ct = default)
    {
        if (_scopeFactory is null)
        {
            return RunWithDeadlockRetryAsync(token => ConsumeOnceAsync(salesOrderId, idempotencyKey, token), ct);
        }

        // Attempt 0 runs in the ambient scope (happy-path semantics unchanged);
        // only a genuine 1205 replay runs fresh-scope, where the victim
        // context's tracked entities must not be reused (D-14 §6).
        return DeadlockRetry.RunAsync(async (attempt, token) =>
        {
            if (attempt == 0)
            {
                await ConsumeOnceAsync(salesOrderId, idempotencyKey, token);
                return;
            }

            using var scope = _scopeFactory.CreateScope();
            // Fresh scope = fresh BranchScopeHolder (fail-closed by default):
            // carry the caller's scope across so branch checks see the same world.
            BranchScopePropagation.Apply(scope.ServiceProvider, _currentBranchScope);
            var self = scope.ServiceProvider.GetRequiredService<ReservationService>();
            await self.ConsumeOnceAsync(salesOrderId, idempotencyKey, token);
        }, IsDeadlock, MaxDeadlockRetries, ct);
    }

    private async Task ConsumeOnceAsync(Guid salesOrderId, string idempotencyKey, CancellationToken ct)
    {
        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("consume", salesOrderId, idempotencyKey);
        string hash = "consume";

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on reservation consume (IDEM-04).");

            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException(
                    "A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        List<Reservation> active = await _db.Reservations
            .Where(r => r.SalesOrderId == salesOrderId && ActiveStatuses.Contains(r.Status))
            .ToListAsync(ct);

        foreach (Reservation reservation in active)
        {
            StockBalance? balance = await LockBalanceAsync(
                reservation.ProductId, reservation.WarehouseId, reservation.LocationId, ct);
            if (balance is null)
            {
                continue;
            }

            decimal qty = reservation.Qty;
            // D-14 defect #4 (brief §15): consuming must keep
            // Reserved == Σ(active Reservation.Qty) and OnHand >= Reserved.
            // A cache below the consumed quantity is drift — fail closed with
            // an explicit guard instead of silently clamping to zero, which
            // would mask the drift and break the reconciliation invariant.
            if (balance.Reserved < qty)
            {
                throw new InvalidOperationException(
                    $"Reserved cache drift on balance ({balance.ProductId}, {balance.WarehouseId}, {balance.LocationId}): " +
                    $"Reserved {balance.Reserved} < consume qty {qty} (D-14 §4/§15 fail-closed).");
            }
            if (balance.OnHand < qty)
            {
                throw new InvalidOperationException(
                    $"OnHand {balance.OnHand} < consume qty {qty} on balance " +
                    $"({balance.ProductId}, {balance.WarehouseId}, {balance.LocationId}) (INV-NEG, D-14 §4).");
            }
            // Decrement Reserved BEFORE posting the Issue so the poster's outbound
            // check (skipped via consumeReservation) sees a consistent balance.
            balance.Reserved -= qty;
            reservation.Status = ReservationStatus.Consumed;

            var movement = new StockMovement
            {
                MovementId = Guid.NewGuid(),
                MovementType = StockMovement.MovementTypes.Issue,
                ProductId = reservation.ProductId,
                WarehouseId = reservation.WarehouseId,
                LocationId = reservation.LocationId,
                Qty = -qty,
                SourceDocumentType = "SalesOrder",
                SourceDocumentId = salesOrderId,
                CreatedAt = DateTimeOffset.UtcNow,
            };
            await _poster.PostAsync(movement, $"{key}:{reservation.Id}", hash, consumeReservation: true, ct);
        }

        await _db.SaveChangesAsync(ct);

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "StockReservationConsumed",
            entityType: "SalesOrder",
            entityId: salesOrderId.ToString(),
            branchId: null,
            detailsJson: null,
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Reconciliation invariant (D-14 §4): asserts
    /// <c>StockBalance.Reserved == Σ(active Reservation.Qty)</c> per balance.
    /// Returns the list of drifting balances (empty ⇒ consistent). Drift is an error
    /// (logged, fail-closed — never silently trusted).
    /// </summary>
    public async Task<IReadOnlyList<ReservedDrift>> ReconcileReservedAsync(CancellationToken ct = default)
    {
        var balances = await _db.StockBalances.ToListAsync(ct);
        var activeSums = await _db.Reservations
            .Where(r => ActiveStatuses.Contains(r.Status))
            .GroupBy(r => new { r.ProductId, r.WarehouseId, r.LocationId })
            .Select(g => new { g.Key.ProductId, g.Key.WarehouseId, g.Key.LocationId, Sum = g.Sum(r => r.Qty) })
            .ToListAsync(ct);
        var byKey = activeSums.ToDictionary(
            x => (x.ProductId, x.WarehouseId, x.LocationId), x => x.Sum);

        var drift = new List<ReservedDrift>();
        foreach (StockBalance balance in balances)
        {
            decimal expected = byKey.TryGetValue((balance.ProductId, balance.WarehouseId, balance.LocationId), out decimal sum)
                ? sum
                : 0m;
            if (balance.Reserved != expected)
            {
                drift.Add(new ReservedDrift(balance.ProductId, balance.WarehouseId, balance.LocationId, balance.Reserved, expected));
            }
        }
        return drift;
    }

    private async Task<List<StockBalance>> LockBalancesAsync(
        Guid productId, Guid warehouseId, Guid? locationId, CancellationToken ct)
    {
        if (locationId is Guid requested)
        {
            return await _db.StockBalances
                .FromSqlInterpolated($"SELECT * FROM inventory.StockBalance WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE ProductId = {productId} AND WarehouseId = {warehouseId} AND LocationId = {requested}")
                .AsTracking()
                .ToListAsync(ct);
        }

        return await _db.StockBalances
            .FromSqlInterpolated($"SELECT * FROM inventory.StockBalance WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE ProductId = {productId} AND WarehouseId = {warehouseId} ORDER BY ProductId, WarehouseId, LocationId")
            .AsTracking()
            .ToListAsync(ct);
    }

    private async Task<StockBalance?> SelectTargetAsync(
        List<StockBalance> balances, Guid? locationId, CancellationToken ct)
    {
        if (balances.Count == 0)
        {
            return null;
        }

        if (locationId is Guid requested)
        {
            return balances.FirstOrDefault(b => b.LocationId == requested);
        }

        var locationInfos = await _locationQuery.GetLocationInfosAsync(
            balances.Select(b => b.LocationId).Distinct(), ct);
        return balances
            .Where(b => locationInfos.TryGetValue(b.LocationId, out var info)
                && info.Type == LocationTypes.Storage && info.IsActive && !info.IsBlocked)
            .OrderByDescending(b => b.OnHand - b.Reserved)
            .FirstOrDefault();
    }

    private async Task<StockBalance?> LockBalanceAsync(
        Guid productId, Guid warehouseId, Guid? locationId, CancellationToken ct)
    {
        if (locationId is Guid requested)
        {
            return await _db.StockBalances
                .FromSqlInterpolated($"SELECT * FROM inventory.StockBalance WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE ProductId = {productId} AND WarehouseId = {warehouseId} AND LocationId = {requested}")
                .AsTracking()
                .FirstOrDefaultAsync(ct);
        }

        List<StockBalance> balances = await _db.StockBalances
            .FromSqlInterpolated($"SELECT * FROM inventory.StockBalance WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE ProductId = {productId} AND WarehouseId = {warehouseId}")
            .AsTracking()
            .ToListAsync(ct);
        if (balances.Count == 0)
        {
            return null;
        }

        var locationInfos = await _locationQuery.GetLocationInfosAsync(
            balances.Select(b => b.LocationId).Distinct(), ct);
        return balances
            .Where(b => locationInfos.TryGetValue(b.LocationId, out var info)
                && info.Type == LocationTypes.Storage && info.IsActive && !info.IsBlocked)
            .OrderByDescending(b => b.OnHand - b.Reserved)
            .FirstOrDefault();
    }

    private static Task RunWithDeadlockRetryAsync(Func<CancellationToken, Task> operation, CancellationToken ct)
        => RunWithDeadlockRetryAsync(operation, IsDeadlock, MaxDeadlockRetries, ct);

    internal static Task RunWithDeadlockRetryAsync(
        Func<CancellationToken, Task> operation,
        Func<Exception, bool> isDeadlock,
        int maxRetries,
        CancellationToken ct)
        => RunWithDeadlockRetryAsyncCore(operation, isDeadlock, maxRetries, ct);

    private static Task RunWithDeadlockRetryAsyncCore(
        Func<CancellationToken, Task> operation,
        Func<Exception, bool> isDeadlock,
        int maxRetries,
        CancellationToken ct)
        => DeadlockRetry.RunAsync(operation, isDeadlock, maxRetries, ct);

    private static Task<T> RunWithDeadlockRetryAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct)
        => RunWithDeadlockRetryAsync(operation, IsDeadlock, MaxDeadlockRetries, ct);

    internal static Task<T> RunWithDeadlockRetryAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        Func<Exception, bool> isDeadlock,
        int maxRetries,
        CancellationToken ct)
        => RunWithDeadlockRetryAsyncCore(operation, isDeadlock, maxRetries, ct);

    private static Task<T> RunWithDeadlockRetryAsyncCore<T>(
        Func<CancellationToken, Task<T>> operation,
        Func<Exception, bool> isDeadlock,
        int maxRetries,
        CancellationToken ct)
        => DeadlockRetry.RunAsync(operation, isDeadlock, maxRetries, ct);

    internal static bool IsDeadlock(Exception ex) =>
        ex is SqlException { Number: 1205 }
        || (ex.InnerException is SqlException { Number: 1205 });

    private static void Validate(ReserveCommand command)
    {
        if (command.SellingBranchId == Guid.Empty)
        {
            throw new ArgumentException("Selling branch is required (INV-020).", nameof(command));
        }
        if (command.Lines is null || command.Lines.Count == 0)
        {
            throw new ArgumentException("At least one reservation line is required (INV-020).");
        }
        foreach (ReservationLineInput line in command.Lines)
        {
            if (line.ProductId == Guid.Empty || line.WarehouseId == Guid.Empty)
            {
                throw new ArgumentException("Product and warehouse are required (INV-020).");
            }
            if (line.Qty <= 0m)
            {
                throw new ArgumentException("Reservation quantity must be positive (INV-020).");
            }
        }
    }

    private static ReservationResultDto DeserializeReplay(string? snapshotJson, ReserveCommand command)
    {
        if (!string.IsNullOrEmpty(snapshotJson))
        {
            ReservationResultDto? snapshot = JsonSerializer.Deserialize<ReservationResultDto>(snapshotJson);
            if (snapshot is not null)
            {
                return snapshot;
            }
        }

        // Fallback (legacy key with no snapshot): report fully backordered.
        var results = command.Lines.Select(l =>
            new ReservationLineResultDto(l.SalesOrderLineId, l.ProductId, l.WarehouseId, l.LocationId ?? Guid.Empty, 0m, l.Qty)).ToList();
        return new ReservationResultDto(command.SalesOrderId, results);
    }

    private string BuildKey(string commandType, Guid salesOrderId, string idempotencyKey)
    {
        string userId = _currentUser.UserId?.ToString() ?? "anonymous";
        return $"reservation:{commandType}:{salesOrderId}:{userId}:{idempotencyKey}";
    }

    private static string ComputeHash(ReserveCommand command)
    {
        var sb = new StringBuilder();
        sb.Append(command.SellingBranchId).Append('|');
        sb.Append(command.Priority.ToString("O")).Append('|');
        foreach (ReservationLineInput line in command.Lines.OrderBy(l => l.ProductId).ThenBy(l => l.WarehouseId))
        {
            sb.Append(line.ProductId).Append(',').Append(line.WarehouseId).Append(',')
              .Append(line.LocationId?.ToString() ?? "").Append(',').Append(line.Qty).Append(';');
        }
        byte[] bytes = Encoding.UTF8.GetBytes(sb.ToString());
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}