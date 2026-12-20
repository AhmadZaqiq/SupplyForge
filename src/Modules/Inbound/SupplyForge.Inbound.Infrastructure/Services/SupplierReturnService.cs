using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SupplyForge.Inbound.Domain;
using SupplyForge.Inbound.Infrastructure.Data;
using SupplyForge.Inventory.Contracts.Receipt;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Outbox;

namespace SupplyForge.Inbound.Infrastructure.Services;

/// <summary>
/// Domain service for supplier returns (INB-039, INB-040, INB-041, INB-042).
/// A supplier return is a separate document from inspection rejection (INB-037)
/// and is never auto-created from inspection. It references rejected/shortage
/// surplus quantity, and shipping posts a SupplierReturn outbound movement from
/// Quarantine (or an agreed location) through the Inventory R contract
/// (INB-041). Publishing <c>SupplierReturnPosted</c> via the outbox notifies
/// Finance to expect a credit/debit note (INB-042). Idempotent (IDEM-01…05),
/// branch-guarded (BRN-010), ambient transaction (MOD-TXN-01).
/// </summary>
public sealed class SupplierReturnService
{
    private readonly InboundDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly ICorrelationIdProvider _correlationIdProvider;
    private readonly IIdempotencyStore _idempotency;
    private readonly IOutbox _outbox;
    private readonly IDbSessionFactory _sessionFactory;
    private readonly IBranchGuard _branchGuard;
    private readonly IAuditWriter _audit;
    private readonly ISupplierReturnCommand _supplierReturn;
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly ICurrentBranchScope? _currentBranchScope;

    public SupplierReturnService(
        InboundDbContext db,
        ICurrentUser currentUser,
        ICorrelationIdProvider correlationIdProvider,
        IIdempotencyStore idempotency,
        IOutbox outbox,
        IDbSessionFactory sessionFactory,
        IBranchGuard branchGuard,
        IAuditWriter audit,
        ISupplierReturnCommand supplierReturn,
        IServiceScopeFactory? scopeFactory = null,
        ICurrentBranchScope? currentBranchScope = null)
    {
        _db = db;
        _currentUser = currentUser;
        _correlationIdProvider = correlationIdProvider;
        _idempotency = idempotency;
        _outbox = outbox;
        _sessionFactory = sessionFactory;
        _branchGuard = branchGuard;
        _audit = audit;
        _supplierReturn = supplierReturn;
        _scopeFactory = scopeFactory;
        _currentBranchScope = currentBranchScope;
    }

    /// <summary>
    /// Creates a Draft supplier return (INB-040). Idempotent by
    /// <paramref name="idempotencyKey"/>. Does not post any stock movement —
    /// that happens on <see cref="ShipReturnAsync"/> (INB-041).
    /// </summary>
    public async Task<Guid> CreateReturnAsync(
        Guid supplierId,
        Guid warehouseId,
        string reason,
        IReadOnlyList<SupplierReturnLineInput> lines,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        await ValidateCreateAsync(supplierId, warehouseId, reason, lines, ct);

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("create", idempotencyKey);
        string hash = ComputeCreateHash(supplierId, warehouseId, reason, lines);
        Guid returnId = DeriveReturnId(key);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                bool exists = await _db.SupplierReturns.AnyAsync(r => r.Id == returnId, ct);
                if (!exists)
                {
                    throw new InvalidOperationException("Idempotency replay found no supplier return for the completed key (IDEM-03).");
                }
                await session.CommitAsync(ct);
                return returnId;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on supplier return create (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        var ret = new SupplierReturn
        {
            Id = returnId,
            BranchId = await ResolveBranchAsync(lines[0].GoodsReceiptLineId, ct),
            Status = SupplierReturnStatus.Draft,
            SupplierId = supplierId,
            WarehouseId = warehouseId,
            Reason = reason.Trim(),
            CreatedAt = DateTimeOffset.UtcNow,
        };

        foreach (SupplierReturnLineInput line in lines)
        {
            ret.Lines.Add(new SupplierReturnLine
            {
                Id = Guid.NewGuid(),
                SupplierReturnId = ret.Id,
                GoodsReceiptLineId = line.GoodsReceiptLineId,
                ProductId = line.ProductId,
                Quantity = line.Quantity,
                LocationId = line.LocationId,
                UnitCost = line.UnitCost,
            });
        }

        _db.SupplierReturns.Add(ret);
        await _db.SaveChangesAsync(ct);

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "SupplierReturnCreated",
            entityType: "SupplierReturn",
            entityId: ret.Id.ToString(),
            branchId: ret.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
        return ret.Id;
    }

    /// <summary>
    /// Ships a Draft/Approved supplier return (INB-040, INB-041). Posts a
    /// SupplierReturn outbound movement per line from the source location
    /// (Quarantine or agreed) through Inventory, transitions status to Shipped,
    /// and publishes <c>SupplierReturnPosted</c> so Finance expects a
    /// credit/debit note (INB-042). Idempotent by
    /// <paramref name="idempotencyKey"/>.
    /// </summary>
    public Task ShipReturnAsync(
        Guid supplierReturnId,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        // D-14 §6 / brief §15 defect #2 remediation: whole-operation 1205 retry
        // in a fresh scope (this service owns the TXN enlisting the poster).
        if (_scopeFactory is null)
        {
            return ShipReturnOnceAsync(supplierReturnId, idempotencyKey, ct);
        }

        // Attempt 0 runs in the ambient scope (happy-path semantics unchanged);
        // only a genuine 1205 replay runs fresh-scope, where the victim
        // context's tracked entities must not be reused (D-14 §6).
        return DeadlockRetry.RunAsync(async (attempt, token) =>
        {
            if (attempt == 0)
            {
                await ShipReturnOnceAsync(supplierReturnId, idempotencyKey, token);
                return;
            }

            using var scope = _scopeFactory.CreateScope();
            BranchScopePropagation.Apply(scope.ServiceProvider, _currentBranchScope);
            var self = scope.ServiceProvider.GetRequiredService<SupplierReturnService>();
            await self.ShipReturnOnceAsync(supplierReturnId, idempotencyKey, token);
        }, IsDeadlockVictim, DeadlockRetry.DefaultMaxRetries, ct);
    }

    private static bool IsDeadlockVictim(Exception ex) =>
        ex is SqlException { Number: 1205 }
        || (ex.InnerException is SqlException { Number: 1205 });

    private async Task ShipReturnOnceAsync(
        Guid supplierReturnId,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("ship", idempotencyKey);
        string hash = ComputeIdHash(supplierReturnId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on supplier return ship (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        SupplierReturn? ret = await _db.SupplierReturns
            .Include(r => r.Lines)
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(r => r.Id == supplierReturnId, ct);
        if (ret is null)
        {
            throw new InvalidOperationException("Supplier return not found (INB-040).");
        }

        _branchGuard.RequireAccess(ret.BranchId);

        if (ret.Status is not (SupplierReturnStatus.Draft or SupplierReturnStatus.Approved))
        {
            throw new InvalidOperationException(
                $"Only Draft/Approved supplier returns can be shipped (INB-040), current status '{ret.Status}'.");
        }

        foreach (SupplierReturnLine line in ret.Lines)
        {
            await _supplierReturn.PostReturnAsync(
                supplierReturnId: ret.Id,
                supplierReturnLineId: line.Id,
                productId: line.ProductId,
                warehouseId: ret.WarehouseId,
                fromLocationId: line.LocationId,
                branchId: ret.BranchId,
                returnQty: line.Quantity,
                unitCost: line.UnitCost,
                idempotencyKey: BuildLineKey(key, line.Id),
                correlationId: _correlationIdProvider.GetCorrelationId(),
                ct);
        }

        ret.Status = SupplierReturnStatus.Shipped;
        ret.ShippedAt = DateTimeOffset.UtcNow;
        ret.UpdatedAt = DateTimeOffset.UtcNow;

        string payload = JsonSerializer.Serialize(new
        {
            supplierReturnId = ret.Id,
            returnNumber = ret.ReturnNumber,
            supplierId = ret.SupplierId,
            branchId = ret.BranchId,
            warehouseId = ret.WarehouseId,
            shippedAt = ret.ShippedAt,
            lines = ret.Lines.Select(l => new
            {
                lineId = l.Id,
                goodsReceiptLineId = l.GoodsReceiptLineId,
                productId = l.ProductId,
                quantity = l.Quantity,
                locationId = l.LocationId,
            }),
        });

        await _outbox.EnqueueAsync(
            eventType: "SupplierReturnPosted",
            payloadJson: payload,
            version: 1,
            correlationId: _correlationIdProvider.GetCorrelationId(),
            causationId: null,
            branchId: ret.BranchId.ToString(),
            ct);

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "SupplierReturnShipped",
            entityType: "SupplierReturn",
            entityId: ret.Id.ToString(),
            branchId: ret.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _db.SaveChangesAsync(ct);
        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Confirms the supplier received the return (Shipped → Confirmed by
    /// Supplier) (INB-040). Idempotent.
    /// </summary>
    public async Task ConfirmBySupplierAsync(
        Guid supplierReturnId,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("confirm", idempotencyKey);
        string hash = ComputeIdHash(supplierReturnId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on supplier return confirm (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        SupplierReturn? ret = await _db.SupplierReturns
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(r => r.Id == supplierReturnId, ct);
        if (ret is null)
        {
            throw new InvalidOperationException("Supplier return not found (INB-040).");
        }

        _branchGuard.RequireAccess(ret.BranchId);

        if (ret.Status != SupplierReturnStatus.Shipped)
        {
            throw new InvalidOperationException(
                $"Only Shipped supplier returns can be confirmed (INB-040), current status '{ret.Status}'.");
        }

        ret.Status = SupplierReturnStatus.ConfirmedBySupplier;
        ret.ConfirmedAt = DateTimeOffset.UtcNow;
        ret.UpdatedAt = DateTimeOffset.UtcNow;

        await _db.SaveChangesAsync(ct);

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "SupplierReturnConfirmed",
            entityType: "SupplierReturn",
            entityId: ret.Id.ToString(),
            branchId: ret.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Closes a confirmed supplier return (Confirmed by Supplier → Closed)
    /// (INB-040). Idempotent.
    /// </summary>
    public async Task CloseReturnAsync(
        Guid supplierReturnId,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("close", idempotencyKey);
        string hash = ComputeIdHash(supplierReturnId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on supplier return close (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        SupplierReturn? ret = await _db.SupplierReturns
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(r => r.Id == supplierReturnId, ct);
        if (ret is null)
        {
            throw new InvalidOperationException("Supplier return not found (INB-040).");
        }

        _branchGuard.RequireAccess(ret.BranchId);

        if (ret.Status != SupplierReturnStatus.ConfirmedBySupplier)
        {
            throw new InvalidOperationException(
                $"Only Confirmed by Supplier returns can be closed (INB-040), current status '{ret.Status}'.");
        }

        ret.Status = SupplierReturnStatus.Closed;
        ret.UpdatedAt = DateTimeOffset.UtcNow;

        await _db.SaveChangesAsync(ct);

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "SupplierReturnClosed",
            entityType: "SupplierReturn",
            entityId: ret.Id.ToString(),
            branchId: ret.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Cancels a Draft/Approved supplier return (→ Cancelled) (INB-040).
    /// A shipped return cannot be cancelled. Idempotent.
    /// </summary>
    public async Task CancelReturnAsync(
        Guid supplierReturnId,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("cancel", idempotencyKey);
        string hash = ComputeIdHash(supplierReturnId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on supplier return cancel (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        SupplierReturn? ret = await _db.SupplierReturns
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(r => r.Id == supplierReturnId, ct);
        if (ret is null)
        {
            throw new InvalidOperationException("Supplier return not found (INB-040).");
        }

        _branchGuard.RequireAccess(ret.BranchId);

        if (ret.Status is not (SupplierReturnStatus.Draft or SupplierReturnStatus.Approved))
        {
            throw new InvalidOperationException(
                $"Only Draft/Approved supplier returns can be cancelled (INB-040), current status '{ret.Status}'.");
        }

        ret.Status = SupplierReturnStatus.Cancelled;
        ret.UpdatedAt = DateTimeOffset.UtcNow;

        await _db.SaveChangesAsync(ct);

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "SupplierReturnCancelled",
            entityType: "SupplierReturn",
            entityId: ret.Id.ToString(),
            branchId: ret.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    private async Task<Guid> ResolveBranchAsync(Guid goodsReceiptLineId, CancellationToken ct)
    {
        // Branch is derived from the source goods receipt line's receipt (DM-1).
        var line = await _db.GoodsReceiptLines
            .Include(l => l.GoodsReceipt)
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(l => l.Id == goodsReceiptLineId, ct)
            ?? throw new InvalidOperationException(
                $"Source goods receipt line {goodsReceiptLineId} not found (INB-037).");
        return line.GoodsReceipt.BranchId;
    }

    private async Task ValidateCreateAsync(
        Guid supplierId,
        Guid warehouseId,
        string reason,
        IReadOnlyList<SupplierReturnLineInput> lines,
        CancellationToken ct)
    {
        if (supplierId == Guid.Empty)
        {
            throw new ArgumentException("Supplier id is required (INB-040).", nameof(supplierId));
        }
        if (warehouseId == Guid.Empty)
        {
            throw new ArgumentException("Warehouse id is required (INB-040).", nameof(warehouseId));
        }
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ArgumentException("Return reason is required (INB-040).", nameof(reason));
        }
        if (lines is null || lines.Count == 0)
        {
            throw new ArgumentException("At least one supplier return line is required (INB-040).", nameof(lines));
        }

        // Load all referenced GoodsReceiptLines in one query
        var grlIds = lines.Select(l => l.GoodsReceiptLineId).Distinct().ToList();
        var goodsReceiptLines = await _db.GoodsReceiptLines
            .IgnoreQueryFilters()
            .Where(grl => grlIds.Contains(grl.Id))
            .Select(grl => new
            {
                grl.Id,
                grl.GoodsReceiptId,
                grl.ProductId,
                grl.UnitCost,
                grl.GoodsReceipt.SupplierId,
                grl.GoodsReceipt.WarehouseId,
                grl.GoodsReceipt.BranchId,
            })
            .ToDictionaryAsync(grl => grl.Id, ct);

        int index = 0;
        foreach (SupplierReturnLineInput line in lines)
        {
            if (line.GoodsReceiptLineId == Guid.Empty)
            {
                throw new ArgumentException($"Return line {index} source goods receipt line is required (INB-037).", nameof(lines));
            }
            if (line.ProductId == Guid.Empty)
            {
                throw new ArgumentException($"Return line {index} product id is required (INB-040).", nameof(lines));
            }
            if (line.Quantity <= 0m)
            {
                throw new ArgumentException($"Return line {index} quantity must be positive (INB-040).", nameof(lines));
            }
            if (line.LocationId == Guid.Empty)
            {
                throw new ArgumentException($"Return line {index} source location is required (INB-041).", nameof(lines));
            }
            if (line.UnitCost < 0m)
            {
                throw new ArgumentException($"Return line {index} unit cost cannot be negative (WAC-03).", nameof(lines));
            }

            // Validate against the source Goods Receipt line
            if (!goodsReceiptLines.TryGetValue(line.GoodsReceiptLineId, out var grl))
            {
                throw new InvalidOperationException(
                    $"Source goods receipt line {line.GoodsReceiptLineId} not found (INB-037).");
            }

            if (grl.ProductId != line.ProductId)
            {
                throw new InvalidOperationException(
                    $"Return line {index} product {line.ProductId} does not match source goods receipt line product {grl.ProductId} (INB-037/040).");
            }

            if (grl.SupplierId != supplierId)
            {
                throw new InvalidOperationException(
                    $"Return line {index} supplier {supplierId} does not match source goods receipt supplier {grl.SupplierId} (INB-037/040).");
            }

            if (grl.WarehouseId != warehouseId)
            {
                throw new InvalidOperationException(
                    $"Return line {index} warehouse {warehouseId} does not match source goods receipt warehouse {grl.WarehouseId} (INB-037/040).");
            }

            // Unit cost should match the original receipt (WAC-03)
            if (Math.Abs(grl.UnitCost - line.UnitCost) > 0.00000001m)
            {
                throw new InvalidOperationException(
                    $"Return line {index} unit cost {line.UnitCost} does not match source goods receipt unit cost {grl.UnitCost} (INB-041/WAC-03).");
            }

            _branchGuard.RequireAccess(grl.BranchId);

            index++;
        }
    }

    private string BuildKey(string commandType, string idempotencyKey)
    {
        string userId = _currentUser.UserId?.ToString() ?? "anonymous";
        return $"supplierreturn:{commandType}:{userId}:{idempotencyKey}";
    }

    private static string BuildLineKey(string parentKey, Guid lineId) =>
        $"{parentKey}:line:{lineId}";

    private static Guid DeriveReturnId(string key)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return new Guid(hash.AsSpan(0, 16));
    }

    private static string ComputeCreateHash(
        Guid supplierId,
        Guid warehouseId,
        string reason,
        IReadOnlyList<SupplierReturnLineInput> lines)
    {
        var sb = new StringBuilder();
        sb.Append(supplierId).Append('|').Append(warehouseId).Append('|').Append(reason).Append('|');
        foreach (SupplierReturnLineInput line in lines.OrderBy(l => l.ProductId))
        {
            sb.Append(line.GoodsReceiptLineId).Append(',')
              .Append(line.ProductId).Append(',')
              .Append(line.Quantity).Append(',')
              .Append(line.LocationId).Append(',')
              .Append(line.UnitCost).Append(';');
        }
        return Hash(sb.ToString());
    }

    private static string ComputeIdHash(Guid id) => Hash(id.ToString());

    private static string Hash(string input)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(input);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}

/// <summary>
/// A single supplier return line input (INB-040).
/// </summary>
public sealed record SupplierReturnLineInput(
    Guid GoodsReceiptLineId,
    Guid ProductId,
    decimal Quantity,
    Guid LocationId,
    decimal UnitCost);