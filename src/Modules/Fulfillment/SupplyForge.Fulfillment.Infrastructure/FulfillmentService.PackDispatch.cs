using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Fulfillment.Infrastructure.Data;
using SupplyForge.Inventory.Contracts.Reservation;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Sales.Contracts;
using SupplyForge.Shared.Idempotency;

namespace SupplyForge.Fulfillment.Infrastructure;

/// <summary>
/// Packing (FUL-020…022), dispatch (FUL-030…035) and order cancellation
/// (FUL-040). Dispatch is one ambient transaction (FUL-032 TXN1): stock
/// consumption through the Inventory contract, the Dispatch rows, the Sales
/// status advance and the <c>ShipmentDispatched</c> outbox event commit or
/// roll back together; the B1 invoice-generation consumer then runs off the
/// outbox after commit (FUL-036, P1B).
/// </summary>
public sealed partial class FulfillmentService
{
    /// <summary>One packaged content row supplied by the caller (FUL-021).</summary>
    public sealed record PackageLineInput(Guid SalesOrderLineId, decimal Qty);

    /// <summary>One dispatched quantity supplied by the caller (FUL-033 partial dispatch).</summary>
    public sealed record DispatchLineInput(Guid SalesOrderLineId, decimal Qty);

    /// <summary>
    /// Creates a package from picked goods (FUL-020/FUL-021). Quantities are
    /// verified against picked-but-unpacked stock per line. The first package
    /// moves the order Picked→Packing; packing the last picked unit moves it
    /// to Packed. Idempotent by key.
    /// </summary>
    public async Task<Guid> CreatePackageAsync(
        Guid fulfillmentOrderId,
        IReadOnlyList<PackageLineInput> lines,
        string idempotencyKey,
        string? code = null,
        decimal? weightKg = null,
        decimal? lengthCm = null,
        decimal? widthCm = null,
        decimal? heightCm = null,
        CancellationToken ct = default)
    {
        if (lines.Count == 0)
        {
            throw new InvalidOperationException("A package requires at least one content line (FUL-021).");
        }

        await using var session = await _sessionFactory.BeginAsync(ct);

        FulfillmentOrder order = await LoadOrderAsync(fulfillmentOrderId, ct);

        string key = BuildKey($"package:{fulfillmentOrderId}", idempotencyKey);
        string hash = ComputePackageHash(fulfillmentOrderId, lines, code, weightKg, lengthCm, widthCm, heightCm, order.SalesOrderId, order.BranchId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                {
                    var existing = await _db.Packages.IgnoreQueryFilters()
                        .Where(pkg => pkg.FulfillmentOrderId == fulfillmentOrderId)
                        .OrderByDescending(pkg => pkg.CreatedAt)
                        .FirstOrDefaultAsync(ct);
                    await session.CommitAsync(ct);
                    return existing?.Id ?? Guid.Empty;
                }
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on package create (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this package create (IDEM-05).");
        }

        if (order.Status is not (FulfillmentOrderStatus.Picked or FulfillmentOrderStatus.Packing))
        {
            throw new InvalidOperationException(
                $"Fulfillment order {fulfillmentOrderId} in status '{order.Status}' cannot be packed (FUL-020).");
        }

        var packedByLine = await PackedQuantitiesByLineAsync(order.Id, ct);
        foreach (var input in lines)
        {
            FulfillmentLine line = order.Lines.FirstOrDefault(l => l.SalesOrderLineId == input.SalesOrderLineId)
                ?? throw new InvalidOperationException(
                    $"Package line references unknown Sales Order line {input.SalesOrderLineId} (FUL-020).");
            decimal packed = packedByLine.GetValueOrDefault(input.SalesOrderLineId);
            if (input.Qty <= 0m || packed + input.Qty > line.QtyPicked)
            {
                throw new InvalidOperationException(
                    $"Package quantity {input.Qty} exceeds picked-but-unpacked stock for Sales Order line {input.SalesOrderLineId} (FUL-020).");
            }
        }

        var package = new Package
        {
            Id = Guid.NewGuid(),
            FulfillmentOrderId = order.Id,
            BranchId = order.BranchId,
            Code = string.IsNullOrWhiteSpace(code) ? $"PKG-{Guid.NewGuid():N}"[..12].ToUpperInvariant() : code,
            WeightKg = weightKg,
            LengthCm = lengthCm,
            WidthCm = widthCm,
            HeightCm = heightCm,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        foreach (var input in lines)
        {
            var line = order.Lines.Single(l => l.SalesOrderLineId == input.SalesOrderLineId);
            package.Lines.Add(new PackageLine
            {
                Id = Guid.NewGuid(),
                SalesOrderLineId = input.SalesOrderLineId,
                ProductId = line.ProductId,
                Qty = input.Qty,
            });
        }

        _db.Packages.Add(package);

        foreach (var input in lines)
        {
            packedByLine[input.SalesOrderLineId] =
                packedByLine.GetValueOrDefault(input.SalesOrderLineId) + input.Qty;
        }

        order.Status = order.Lines.All(l => packedByLine.GetValueOrDefault(l.SalesOrderLineId) >= l.QtyPicked)
            ? FulfillmentOrderStatus.Packed
            : FulfillmentOrderStatus.Packing;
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
                $"Fulfillment order {fulfillmentOrderId} was modified concurrently; rejected (concurrency conflict).", ex);
        }
        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "FulfillmentPackageCreated",
            entityType: "FulfillmentOrder",
            entityId: fulfillmentOrderId.ToString(),
            branchId: order.BranchId.ToString(),
            detailsJson: package.Code,
            ct);
        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
        return package.Id;
    }

    /// <summary>Marks a fully packed order ready for dispatch (FUL-002 Packed→Ready for Dispatch).</summary>
    public async Task MarkReadyForDispatchAsync(Guid fulfillmentOrderId, string idempotencyKey, CancellationToken ct = default)
    {
        await using var session = await _sessionFactory.BeginAsync(ct);

        FulfillmentOrder order = await LoadOrderAsync(fulfillmentOrderId, ct);

        string key = BuildKey($"ready:{fulfillmentOrderId}", idempotencyKey);
        string hash = ComputeHash(fulfillmentOrderId, order.SalesOrderId, order.BranchId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on ready-for-dispatch (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this command (IDEM-05).");
        }

        if (order.Status == FulfillmentOrderStatus.ReadyForDispatch)
        {
            await _idempotency.CompleteAsync(key, null, ct);
            await session.CommitAsync(ct);
            return;
        }

        if (order.Status != FulfillmentOrderStatus.Packed)
        {
            throw new InvalidOperationException(
                $"Fulfillment order {fulfillmentOrderId} in status '{order.Status}' cannot become ready for dispatch (FUL-002).");
        }

        order.Status = FulfillmentOrderStatus.ReadyForDispatch;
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
                $"Fulfillment order {fulfillmentOrderId} was modified concurrently; rejected (concurrency conflict).", ex);
        }
        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "FulfillmentReadyForDispatch",
            entityType: "FulfillmentOrder",
            entityId: fulfillmentOrderId.ToString(),
            branchId: order.BranchId.ToString(),
            detailsJson: null,
            ct);
        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Dispatches packed goods (FUL-030…035): consumes picked quantities
    /// through Inventory (INV-026), records the Dispatch, advances the Sales
    /// Order status (SAL-031) and enqueues <c>ShipmentDispatched</c> — all in
    /// one transaction (FUL-032 TXN1). Partial dispatch is allowed (FUL-033):
    /// pass explicit lines, or null to dispatch everything packed-undispatched.
    /// Returns the committed DispatchId.
    /// </summary>
    public async Task<Guid> DispatchAsync(
        Guid fulfillmentOrderId,
        IReadOnlyList<DispatchLineInput>? lines,
        string idempotencyKey,
        Guid? carrierId = null,
        string? trackingNumber = null,
        CancellationToken ct = default)
    {
        if (_reservationCommand is null || !_reservationCommand.IsEnabled)
        {
            throw new InvalidOperationException(
                "Stock reservation is disabled (Inventory:Reservation:Enabled=false); dispatch fails closed (FUL-031/INV-026).");
        }

        if (_outbox is null)
        {
            throw new InvalidOperationException(
                "Outbox writer is unavailable; dispatch fails closed because the shipment handoff cannot be recorded (FUL-032).");
        }

        await using var session = await _sessionFactory.BeginAsync(ct);

        FulfillmentOrder order = await LoadOrderAsync(fulfillmentOrderId, ct);

        string key = BuildKey($"dispatch:{fulfillmentOrderId}", idempotencyKey);
        string hash = ComputeDispatchHash(fulfillmentOrderId, lines, carrierId, trackingNumber, order.SalesOrderId, order.BranchId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                {
                    var existing = await _db.Dispatches.IgnoreQueryFilters()
                        .Where(d => d.FulfillmentOrderId == fulfillmentOrderId)
                        .OrderByDescending(d => d.DispatchedAt)
                        .FirstOrDefaultAsync(ct);
                    await session.CommitAsync(ct);
                    return existing?.Id ?? Guid.Empty;
                }
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on dispatch (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this dispatch (IDEM-05).");
        }

        if (order.Status is not (FulfillmentOrderStatus.Packed or FulfillmentOrderStatus.ReadyForDispatch))
        {
            throw new InvalidOperationException(
                $"Fulfillment order {fulfillmentOrderId} in status '{order.Status}' cannot be dispatched (FUL-030).");
        }

        if (carrierId is { } carrier && _carrierQuery is not null &&
            await _carrierQuery.GetCarrierAsync(carrier, ct) is null)
        {
            throw new InvalidOperationException(
                $"Carrier {carrier} was not found (FUL-030/SHP-001).");
        }

        var dispatchedByLine = await DispatchedQuantitiesByLineAsync(order.Id, ct);
        var dispatchLines = new List<(FulfillmentLine Line, decimal Qty)>();
        if (lines is null)
        {
            foreach (var line in order.Lines)
            {
                decimal remaining = line.QtyPicked - dispatchedByLine.GetValueOrDefault(line.SalesOrderLineId);
                if (remaining > 0m)
                {
                    dispatchLines.Add((line, remaining));
                }
            }
        }
        else
        {
            foreach (var input in lines)
            {
                FulfillmentLine line = order.Lines.FirstOrDefault(l => l.SalesOrderLineId == input.SalesOrderLineId)
                    ?? throw new InvalidOperationException(
                        $"Dispatch line references unknown Sales Order line {input.SalesOrderLineId} (FUL-033).");
                decimal remaining = line.QtyPicked - dispatchedByLine.GetValueOrDefault(input.SalesOrderLineId);
                if (input.Qty <= 0m || input.Qty > remaining)
                {
                    throw new InvalidOperationException(
                        $"Dispatch quantity {input.Qty} exceeds packed-undispatched stock {remaining} (FUL-033).");
                }

                dispatchLines.Add((line, input.Qty));
            }
        }

        if (dispatchLines.Count == 0)
        {
            throw new InvalidOperationException(
                $"Fulfillment order {fulfillmentOrderId} has no packed goods left to dispatch (FUL-030).");
        }

        var dispatchId = Guid.NewGuid();
        var dispatch = new Dispatch
        {
            Id = dispatchId,
            FulfillmentOrderId = order.Id,
            SalesOrderId = order.SalesOrderId,
            BranchId = order.BranchId,
            CustomerId = await CustomerIdOfAsync(order.SalesOrderId, ct),
            CarrierId = carrierId,
            TrackingNumber = trackingNumber,
            Status = "Dispatched",
            DispatchedAt = DateTimeOffset.UtcNow,
            DispatchedByUserId = _currentUser.UserId,
        };
        foreach (var (line, qty) in dispatchLines)
        {
            dispatch.Lines.Add(new DispatchLine
            {
                Id = Guid.NewGuid(),
                SalesOrderLineId = line.SalesOrderLineId,
                ProductId = line.ProductId,
                Qty = qty,
            });
        }

        _db.Dispatches.Add(dispatch);

        // FUL-031/INV-026: consume picked-reserved per line inside this TXN.
        foreach (var (line, qty) in dispatchLines)
        {
            await _reservationCommand.ConsumePickedAsync(
                order.SalesOrderId, line.SalesOrderLineId, qty, dispatchId, idempotencyKey, ct);
        }

        foreach (var (line, qty) in dispatchLines)
        {
            dispatchedByLine[line.SalesOrderLineId] =
                dispatchedByLine.GetValueOrDefault(line.SalesOrderLineId) + qty;
        }

        bool fullyDispatched = order.Lines.All(l =>
            dispatchedByLine.GetValueOrDefault(l.SalesOrderLineId) >= l.QtyPicked);
        order.Status = fullyDispatched
            ? FulfillmentOrderStatus.Dispatched
            : FulfillmentOrderStatus.ReadyForDispatch;
        order.UpdatedAt = DateTimeOffset.UtcNow;

        // SAL-031: Shipped only when every fulfillment demand of the order is
        // dispatched and no active unpicked reservation remains; else Partially.
        if (_salesStatus is not null)
        {
            bool shipped = fullyDispatched && await IsSalesOrderFullyDispatchedAsync(order.SalesOrderId, order.Id, ct);
            await _salesStatus.AdvanceFulfillmentStatusAsync(
                order.SalesOrderId,
                shipped ? SalesOrderStatusCodes.Shipped : SalesOrderStatusCodes.PartiallyShipped,
                idempotencyKey,
                ct);
        }

        // FIN-020 (owner D4): enrich the payload with the frozen Sales Order
        // line prices so Finance can persist its dispatch snapshot from the
        // event alone (MOD-5: Finance never calls Sales/Fulfillment
        // contracts). Additive v1 fields only (OUT-05); fail closed if a
        // frozen line is missing — never invent a price.
        SalesOrderDetailDto salesOrder = await _salesOrderQuery.GetSalesOrderDetailAsync(order.SalesOrderId, ct)
            ?? throw new InvalidOperationException(
                $"Sales order {order.SalesOrderId} was not found in the caller's branch scope (FUL-032/FIN-020).");
        var frozenByLine = salesOrder.Lines.ToDictionary(l => l.Id);
        var payloadLines = dispatchLines.Select(x =>
        {
            SalesOrderLineDto frozen = frozenByLine.TryGetValue(x.Line.SalesOrderLineId, out var f)
                ? f
                : throw new InvalidOperationException(
                    $"Sales Order line {x.Line.SalesOrderLineId} was not found on Sales Order {order.SalesOrderId} (FUL-032/FIN-020).");
            return new
            {
                x.Line.SalesOrderLineId,
                x.Line.ProductId,
                x.Qty,
                frozen.UnitPrice,
                frozen.Discount,
                frozen.TaxRate,
                // FIN-020 INC3 (D8): frozen SO line totals for discount
                // proration and the final-invoice rounding remainder.
                SalesOrderQty = frozen.Qty,
                SalesOrderNetAmount = frozen.NetAmount,
                SalesOrderTaxAmount = frozen.TaxAmount,
                SalesOrderTotalAmount = frozen.TotalAmount,
            };
        }).ToList();

        // FUL-032 TXN1 outbox: B1's consumer keys invoice generation off this
        // payload (DispatchId/SalesOrderId/BranchId/CustomerId).
        var payload = JsonSerializer.Serialize(new
        {
            DispatchId = dispatch.Id,
            order.SalesOrderId,
            order.BranchId,
            dispatch.CustomerId,
            dispatch.CarrierId,
            dispatch.TrackingNumber,
            FulfillmentOrderId = order.Id,
            dispatch.DispatchedAt,
            Lines = payloadLines,
        });
        await _outbox.EnqueueAsync(
            "ShipmentDispatched",
            payload,
            version: 1,
            correlationId: dispatch.Id.ToString(),
            causationId: null,
            branchId: order.BranchId.ToString(),
            ct);

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            await session.RollbackAsync(ct);
            await _idempotency.ReleaseAsync(key, ct);
            throw new ConcurrencyConflictException(
                $"Dispatch {dispatch.Id} was modified concurrently; rejected (concurrency conflict).", ex);
        }
        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "FulfillmentDispatched",
            entityType: "FulfillmentOrder",
            entityId: fulfillmentOrderId.ToString(),
            branchId: order.BranchId.ToString(),
            detailsJson: dispatch.Id.ToString(),
            ct);
        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
        return dispatch.Id;
    }

    /// <summary>
    /// Cancels a fulfillment order before dispatch (FUL-040): picked goods
    /// return Staging→Storage, reservations release (INV-025), and any
    /// short-pick backorder of the order is cancelled with its lines. After a
    /// Fulfillment cancel, Sales cancel (SAL-051) is unblocked.
    /// </summary>
    public async Task CancelOrderAsync(Guid fulfillmentOrderId, string idempotencyKey, CancellationToken ct = default)
    {
        if (_reservationCommand is null || !_reservationCommand.IsEnabled)
        {
            throw new InvalidOperationException(
                "Stock reservation is disabled (Inventory:Reservation:Enabled=false); fulfillment cancel fails closed (FUL-040).");
        }

        await using var session = await _sessionFactory.BeginAsync(ct);

        FulfillmentOrder order = await LoadOrderAsync(fulfillmentOrderId, ct);

        string key = BuildKey($"cancel:{fulfillmentOrderId}", idempotencyKey);
        string hash = ComputeHash(fulfillmentOrderId, order.SalesOrderId, order.BranchId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on fulfillment cancel (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this fulfillment cancel (IDEM-05).");
        }

        if (order.Status is FulfillmentOrderStatus.Dispatched or FulfillmentOrderStatus.Cancelled)
        {
            throw new InvalidOperationException(
                $"Fulfillment order {fulfillmentOrderId} in status '{order.Status}' cannot be cancelled (FUL-040).");
        }

        foreach (var line in order.Lines.OrderBy(l => l.Id))
        {
            if (line.QtyPicked > 0m)
            {
                await _reservationCommand.ReturnPickedAsync(
                    order.SalesOrderId, line.SalesOrderLineId, line.QtyPicked, idempotencyKey, ct);
                line.QtyPicked = 0m;
            }

            await _reservationCommand.ReleaseLineAsync(
                order.SalesOrderId, line.SalesOrderLineId, idempotencyKey, ct);
        }

        order.Status = FulfillmentOrderStatus.Cancelled;
        order.AssignedUserId = null;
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
                $"Fulfillment order {fulfillmentOrderId} was modified concurrently; rejected (concurrency conflict).", ex);
        }
        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "FulfillmentOrderCancelled",
            entityType: "FulfillmentOrder",
            entityId: fulfillmentOrderId.ToString(),
            branchId: order.BranchId.ToString(),
            detailsJson: null,
            ct);
        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    private async Task<Dictionary<Guid, decimal>> PackedQuantitiesByLineAsync(Guid fulfillmentOrderId, CancellationToken ct)
    {
        var rows = await _db.PackageLines.AsNoTracking()
            .Where(pl => pl.Package!.FulfillmentOrderId == fulfillmentOrderId)
            .GroupBy(pl => pl.SalesOrderLineId)
            .Select(g => new { LineId = g.Key, Qty = g.Sum(x => x.Qty) })
            .ToListAsync(ct);
        return rows.ToDictionary(r => r.LineId, r => r.Qty);
    }

    private async Task<Dictionary<Guid, decimal>> DispatchedQuantitiesByLineAsync(Guid fulfillmentOrderId, CancellationToken ct)
    {
        var rows = await _db.DispatchLines.AsNoTracking()
            .Where(dl => dl.Dispatch!.FulfillmentOrderId == fulfillmentOrderId)
            .GroupBy(dl => dl.SalesOrderLineId)
            .Select(g => new { LineId = g.Key, Qty = g.Sum(x => x.Qty) })
            .ToListAsync(ct);
        return rows.ToDictionary(r => r.LineId, r => r.Qty);
    }

    private async Task<Guid> CustomerIdOfAsync(Guid salesOrderId, CancellationToken ct)
    {
        var summary = await _salesOrderQuery.GetSalesOrderAsync(salesOrderId, ct);
        return summary?.CustomerId
            ?? throw new InvalidOperationException(
                $"Sales order {salesOrderId} was not found in the caller's branch scope (FUL-032).");
    }

    /// <summary>
    /// True when every fulfillment order of the Sales Order is fully
    /// dispatched. (Short-picked remainders live on as backorders and keep the
    /// order Partially Shipped until allocator fulfillment + a later dispatch.)
    /// </summary>
    private async Task<bool> IsSalesOrderFullyDispatchedAsync(
        Guid salesOrderId, Guid currentOrderId, CancellationToken ct)
    {
        // The current order's Dispatched status is not flushed yet (same TXN),
        // so it is excluded and judged by the caller's fullyDispatched flag;
        // every OTHER order of the Sales Order must already be closed.
        var openOrders = await _db.FulfillmentOrders.IgnoreQueryFilters().AsNoTracking()
            .Where(o => o.SalesOrderId == salesOrderId && o.Id != currentOrderId &&
                o.Status != FulfillmentOrderStatus.Dispatched &&
                o.Status != FulfillmentOrderStatus.Cancelled)
            .CountAsync(ct);
        return openOrders == 0;
    }
}
