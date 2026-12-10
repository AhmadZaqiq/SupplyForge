using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SupplyForge.Inbound.Domain;
using SupplyForge.Inbound.Infrastructure.Data;
using SupplyForge.Inventory.Contracts.Receipt;
using SupplyForge.MasterData.Contracts.Product;
using SupplyForge.MasterData.Contracts.Warehouse;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Procurement.Contracts.Receipt;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Outbox;
using SupplyForge.Shared.Sequencing;

namespace SupplyForge.Inbound.Infrastructure.Services;

/// <summary>
/// Domain service for Goods Receipt lifecycle (INB-020 through INB-026, INB-024).
/// Creates a Draft goods receipt against purchase order lines, posts it by
/// calling the Inventory R contract (receipt movement + StockBalance + WAC)
/// and the Procurement R contract (PO received counters + PO status), then
/// publishes GoodsReceived via the outbox — all in one ambient transaction
/// (MOD-TXN-01, §4.5.4).
/// <para>
/// INV-065 (decrement incoming projection in the same TXN) is owner-blocked
/// (OD-07, ADR-020) and is not implemented here; the call site is reserved.
/// </para>
/// </summary>
public sealed class GoodsReceiptService
{
    private const string SequenceScope = "inbound";
    private const string SequencePrefix = "GRN";
    private const int SequencePadWidth = 6;

    private readonly InboundDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly ICorrelationIdProvider _correlationIdProvider;
    private readonly IIdempotencyStore _idempotency;
    private readonly IOutbox _outbox;
    private readonly IDocumentSequenceService _sequences;
    private readonly IWarehouseBranchResolver _warehouseBranchResolver;
    private readonly IBranchGuard _branchGuard;
    private readonly IAuditWriter _audit;
    private readonly IDbSessionFactory _sessionFactory;
    private readonly IInventoryReceiptCommand _inventoryReceipt;
    private readonly IPurchaseOrderReceiptUpdate _poReceiptUpdate;
    private readonly IPurchaseOrderLineQuery _poLineQuery;
    private readonly IProductQuery _productQuery;
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly ICurrentBranchScope? _currentBranchScope;

    public GoodsReceiptService(
        InboundDbContext db,
        ICurrentUser currentUser,
        ICorrelationIdProvider correlationIdProvider,
        IIdempotencyStore idempotency,
        IOutbox outbox,
        IDocumentSequenceService sequences,
        IWarehouseBranchResolver warehouseBranchResolver,
        IBranchGuard branchGuard,
        IAuditWriter audit,
        IDbSessionFactory sessionFactory,
        IInventoryReceiptCommand inventoryReceipt,
        IPurchaseOrderReceiptUpdate poReceiptUpdate,
        IPurchaseOrderLineQuery poLineQuery,
        IProductQuery productQuery,
        IServiceScopeFactory? scopeFactory = null,
        ICurrentBranchScope? currentBranchScope = null)
    {
        _db = db;
        _currentUser = currentUser;
        _correlationIdProvider = correlationIdProvider;
        _idempotency = idempotency;
        _outbox = outbox;
        _sequences = sequences;
        _warehouseBranchResolver = warehouseBranchResolver;
        _branchGuard = branchGuard;
        _audit = audit;
        _sessionFactory = sessionFactory;
        _inventoryReceipt = inventoryReceipt;
        _poReceiptUpdate = poReceiptUpdate;
        _poLineQuery = poLineQuery;
        _productQuery = productQuery;
        _scopeFactory = scopeFactory;
        _currentBranchScope = currentBranchScope;
    }

    /// <summary>
    /// Creates a Draft goods receipt (INB-020). Idempotent by
    /// <paramref name="idempotencyKey"/>.
    /// </summary>
    public async Task<Guid> CreateGoodsReceiptAsync(
        CreateGoodsReceiptCommand command,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        ValidateCommand(command);

        Guid? branchId = await _warehouseBranchResolver.GetBranchIdAsync(command.WarehouseId, ct);
        if (branchId is null)
        {
            throw new BranchNotFoundException(
                $"Warehouse {command.WarehouseId} not found (BRN-012).");
        }

        _branchGuard.RequireAccess(branchId.Value);

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("create", idempotencyKey);
        string hash = ComputeCommandHash(command);
        Guid grId = DeriveGrId(key);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                bool exists = await _db.GoodsReceipts.AnyAsync(g => g.Id == grId, ct);
                if (!exists)
                {
                    throw new InvalidOperationException("Idempotency replay found no goods receipt for the completed key (IDEM-03).");
                }
                await session.CommitAsync(ct);
                return grId;

            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on GR create (IDEM-04).");

            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        var gr = new GoodsReceipt
        {
            Id = grId,
            ReceiptNumber = null,
            BranchId = branchId.Value,
            Status = GoodsReceiptStatus.Draft,
            ExpectedDeliveryId = command.ExpectedDeliveryId,
            SupplierId = command.SupplierId,
            DeliveryNote = command.DeliveryNote,
            Carrier = command.Carrier,
            DeliveredAt = command.DeliveredAt,
            WarehouseId = command.WarehouseId,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        foreach (GoodsReceiptLineInput line in command.Lines)
        {
            bool matched = await _poLineQuery.PoLineExistsAsync(
                line.PurchaseOrderId, line.ProductId, ct);
            gr.Lines.Add(new GoodsReceiptLine
            {
                Id = Guid.NewGuid(),
                GoodsReceiptId = gr.Id,
                PurchaseOrderId = line.PurchaseOrderId,
                ProductId = line.ProductId,
                ReceivedQty = line.ReceivedQty,
                RejectedQty = 0m,
                Unit = line.Unit,
                LocationId = line.LocationId,
                UnitCost = line.UnitCost,
                IsMatched = matched,
            });
        }

        _db.GoodsReceipts.Add(gr);
        await _db.SaveChangesAsync(ct);

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "GoodsReceiptCreated",
            entityType: "GoodsReceipt",
            entityId: gr.Id.ToString(),
            branchId: gr.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
        return gr.Id;
    }

    /// <summary>
    /// Posts a Draft goods receipt (Draft → Received/Under Inspection).
    /// For each line: posts an Inventory Receipt movement (StockBalance +
    /// ProductCost WAC) via <see cref="IInventoryReceiptCommand"/>, then
    /// updates the PO received counter via <see cref="IPurchaseOrderReceiptUpdate"/>.
    /// Publishes <c>GoodsReceived</c> outbox event after commit (INB-025).
    /// Idempotent by <paramref name="idempotencyKey"/>.
    /// </summary>
    public Task PostGoodsReceiptAsync(
        Guid goodsReceiptId,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        // D-14 §6 / brief §15 defect #2 remediation: this service owns the ambient
        // TXN that enlists the Inventory poster; a 1205 victim must replay the
        // WHOLE post in a fresh scope (fresh DbContexts), not just the poster
        // call inside the dead TXN. Claims roll back with the TXN and re-claim.
        if (_scopeFactory is null)
        {
            return PostGoodsReceiptOnceAsync(goodsReceiptId, idempotencyKey, ct);
        }

        // Attempt 0 runs in the ambient scope (happy-path semantics unchanged);
        // only a genuine 1205 replay runs fresh-scope, where the victim
        // context's tracked entities must not be reused (D-14 §6).
        return DeadlockRetry.RunAsync(async (attempt, token) =>
        {
            if (attempt == 0)
            {
                await PostGoodsReceiptOnceAsync(goodsReceiptId, idempotencyKey, token);
                return;
            }

            using var scope = _scopeFactory.CreateScope();
            BranchScopePropagation.Apply(scope.ServiceProvider, _currentBranchScope);
            var self = scope.ServiceProvider.GetRequiredService<GoodsReceiptService>();
            await self.PostGoodsReceiptOnceAsync(goodsReceiptId, idempotencyKey, token);
        }, IsDeadlockVictim, DeadlockRetry.DefaultMaxRetries, ct);
    }

    private static bool IsDeadlockVictim(Exception ex) =>
        ex is SqlException { Number: 1205 }
        || (ex.InnerException is SqlException { Number: 1205 });

    private async Task PostGoodsReceiptOnceAsync(
        Guid goodsReceiptId,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("post", idempotencyKey);
        string hash = ComputeIdHash(goodsReceiptId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on GR post (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        GoodsReceipt? gr = await _db.GoodsReceipts
            .Include(g => g.Lines)
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(g => g.Id == goodsReceiptId, ct);
        if (gr is null)
        {
            throw new InvalidOperationException("Goods receipt not found.");
        }

        _branchGuard.RequireAccess(gr.BranchId);

        if (gr.Status != GoodsReceiptStatus.Draft)
        {
            throw new InvalidOperationException("Only Draft goods receipts can be posted (INB-021).");
        }

        // INB-011: cannot receive into stock until every line is matched to a PO line.
        if (gr.Lines.Any(l => !l.IsMatched))
        {
            throw new InvalidOperationException(
                "Goods receipt has unmatched lines (INB-011): cannot receive into stock until every line matches a PO line.");
        }

        // PRC-056 / INB-023: over-receipt tolerance validation.
        // Default tolerance is 0%: any received qty above ordered qty is blocked.
        foreach (GoodsReceiptLine line in gr.Lines)
        {
            PoLineDto? poLine = await _poLineQuery.GetPoLineAsync(
                line.PurchaseOrderId, line.ProductId, ct);
            if (poLine is null)
            {
                throw new InvalidOperationException(
                    $"PO line not found for PurchaseOrderId={line.PurchaseOrderId}, ProductId={line.ProductId} (PRC-056/INB-023).");
            }

            decimal maxAllowed = poLine.OrderedQty * (1m + poLine.TolerancePercent / 100m);
            decimal projectedReceived = poLine.ReceivedQty + line.ReceivedQty;
            if (projectedReceived > maxAllowed)
            {
                throw new InvalidOperationException(
                    $"Over-receipt beyond tolerance (PRC-056/INB-023): PO line ordered={poLine.OrderedQty}, " +
                    $"already received={poLine.ReceivedQty}, this receipt={line.ReceivedQty}, " +
                    $"tolerance={poLine.TolerancePercent}%, max allowed={maxAllowed}.");
            }
        }

        foreach (GoodsReceiptLine line in gr.Lines)
        {
            // Inventory R: post Receipt movement, update StockBalance + ProductCost (WAC)
            await _inventoryReceipt.PostReceiptAsync(
                receiptId: gr.Id,
                receiptLineId: line.Id,
                productId: line.ProductId,
                warehouseId: gr.WarehouseId,
                locationId: line.LocationId,
                branchId: gr.BranchId,
                receivedQty: line.ReceivedQty,
                unitCost: line.UnitCost,
                idempotencyKey: BuildLineKey(key, line.Id),
                correlationId: _correlationIdProvider.GetCorrelationId(),
                ct);

            // Procurement R: update PO received counter + PO status (PRC-055, PRC-056)
            await _poReceiptUpdate.UpdateReceivedQtyAsync(
                purchaseOrderId: line.PurchaseOrderId,
                productId: line.ProductId,
                receivedQtyDelta: line.ReceivedQty,
                rejectedQtyDelta: line.RejectedQty,
                idempotencyKey: BuildLineKey(key, line.Id),
                correlationId: _correlationIdProvider.GetCorrelationId(),
                ct);
        }

        // INV-065 (decrement incoming projection in same TXN) is owner-blocked
        // (OD-07, ADR-020). Reserved call site:
        // await _incomingProjection.DecrementAsync(gr.WarehouseId, ...);

        // INB-030/INB-038: if any line's product requires inspection, the GR
        // goes to Under Inspection; otherwise it posts straight to Received.
        bool anyInspectionRequired = false;
        foreach (GoodsReceiptLine line in gr.Lines)
        {
            ProductDto? product = await _productQuery.GetProductAsync(line.ProductId, ct);
            if (product is not null && product.RequiresInspection)
            {
                anyInspectionRequired = true;
                break;
            }
        }

        gr.Status = anyInspectionRequired
            ? GoodsReceiptStatus.UnderInspection
            : GoodsReceiptStatus.Received;
        gr.UpdatedAt = DateTimeOffset.UtcNow;

        string payload = JsonSerializer.Serialize(new
        {
            goodsReceiptId = gr.Id,
            receiptNumber = gr.ReceiptNumber,
            branchId = gr.BranchId,
            warehouseId = gr.WarehouseId,
            supplierId = gr.SupplierId,
            deliveredAt = gr.DeliveredAt,
            postedAt = gr.UpdatedAt,
            postedBy = _currentUser.UserId?.ToString() ?? string.Empty,
            lines = gr.Lines.Select(l => new
            {
                lineId = l.Id,
                purchaseOrderId = l.PurchaseOrderId,
                productId = l.ProductId,
                receivedQty = l.ReceivedQty,
                locationId = l.LocationId,
            }),
        });

        await _outbox.EnqueueAsync(
            eventType: "GoodsReceived",
            payloadJson: payload,
            version: 1,
            correlationId: _correlationIdProvider.GetCorrelationId(),
            causationId: null,
            branchId: gr.BranchId.ToString(),
            ct);

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "GoodsReceiptPosted",
            entityType: "GoodsReceipt",
            entityId: gr.Id.ToString(),
            branchId: gr.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _db.SaveChangesAsync(ct);
        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Cancels a Draft goods receipt (Draft → Cancelled). Audit-only.
    /// </summary>
    public async Task CancelGoodsReceiptAsync(
        Guid goodsReceiptId,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey("cancel", idempotencyKey);
        string hash = ComputeIdHash(goodsReceiptId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on GR cancel (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        GoodsReceipt? gr = await _db.GoodsReceipts.IgnoreQueryFilters().FirstOrDefaultAsync(g => g.Id == goodsReceiptId, ct);
        if (gr is null)
        {
            throw new InvalidOperationException("Goods receipt not found.");
        }

        _branchGuard.RequireAccess(gr.BranchId);

        if (gr.Status != GoodsReceiptStatus.Draft)
        {
            throw new InvalidOperationException("Only Draft goods receipts can be cancelled (INB-021).");
        }

        gr.Status = GoodsReceiptStatus.Cancelled;
        gr.UpdatedAt = DateTimeOffset.UtcNow;

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "GoodsReceiptCancelled",
            entityType: "GoodsReceipt",
            entityId: gr.Id.ToString(),
            branchId: gr.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _db.SaveChangesAsync(ct);
        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    private static void ValidateCommand(CreateGoodsReceiptCommand command)
    {
        if (command.SupplierId == Guid.Empty)
        {
            throw new ArgumentException("Supplier id is required (INB-020).", nameof(command));
        }
        if (command.DeliveredAt > DateTimeOffset.UtcNow)
        {
            throw new ArgumentException("Delivery timestamp cannot be in the future (INB-010).", nameof(command));
        }
        if (command.Lines is null || command.Lines.Count == 0)
        {
            throw new ArgumentException("At least one goods receipt line is required (INB-020).", nameof(command));
        }

        int index = 0;
        foreach (GoodsReceiptLineInput line in command.Lines)
        {
            if (line.PurchaseOrderId == Guid.Empty)
            {
                throw new ArgumentException(
                    $"GR line {index} has an empty PurchaseOrderId (INB-020).", nameof(command));
            }
            if (line.ProductId == Guid.Empty)
            {
                throw new ArgumentException(
                    $"GR line {index} has an empty ProductId (INB-020, DM-4).", nameof(command));
            }
            if (line.ReceivedQty <= 0m)
            {
                throw new ArgumentException(
                    $"GR line {index} received quantity must be positive (INB-020).", nameof(command));
            }
            if (string.IsNullOrWhiteSpace(line.Unit))
            {
                throw new ArgumentException(
                    $"GR line {index} unit is required (INB-020).", nameof(command));
            }
            if (line.LocationId == Guid.Empty)
            {
                throw new ArgumentException(
                    $"GR line {index} location is required (INB-024).", nameof(command));
            }
            if (line.UnitCost < 0m)
            {
                throw new ArgumentException(
                    $"GR line {index} unit cost cannot be negative (WAC-03).", nameof(command));
            }
            index++;
        }
    }

    private string BuildKey(string commandType, string idempotencyKey)
    {
        string userId = _currentUser.UserId?.ToString() ?? "anonymous";
        return $"goodsreceipt:{commandType}:{userId}:{idempotencyKey}";
    }

    private static string BuildLineKey(string parentKey, Guid lineId) =>
        $"{parentKey}:line:{lineId}";

    private static Guid DeriveGrId(string key)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return new Guid(hash.AsSpan(0, 16));
    }

    private static string ComputeCommandHash(CreateGoodsReceiptCommand command)
    {
        var sb = new StringBuilder();
        sb.Append(command.ExpectedDeliveryId?.ToString() ?? "null").Append('|');
        sb.Append(command.SupplierId).Append('|');
        sb.Append(command.DeliveryNote ?? "").Append('|');
        sb.Append(command.Carrier ?? "").Append('|');
        sb.Append(command.DeliveredAt.ToString("O")).Append('|');
        sb.Append(command.WarehouseId).Append('|');
        foreach (GoodsReceiptLineInput line in command.Lines.OrderBy(l => l.ProductId))
        {
            sb.Append(line.PurchaseOrderId).Append(',')
              .Append(line.ProductId).Append(',')
              .Append(line.ReceivedQty).Append(',')
              .Append(line.Unit).Append(',')
              .Append(line.LocationId).Append(',')
              .Append(line.UnitCost).Append(';');
        }
        return Hash(sb.ToString());
    }

    private static string ComputeIdHash(Guid grId) => Hash(grId.ToString());

    private static string Hash(string input)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(input);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}

/// <summary>
/// Command to create a Draft goods receipt (INB-020).
/// </summary>
public sealed record CreateGoodsReceiptCommand(
    Guid? ExpectedDeliveryId,
    Guid SupplierId,
    string? DeliveryNote,
    string? Carrier,
    DateTimeOffset DeliveredAt,
    Guid WarehouseId,
    IReadOnlyList<GoodsReceiptLineInput> Lines);

/// <summary>
/// A single goods receipt line input (INB-020).
/// </summary>
public sealed record GoodsReceiptLineInput(
    Guid PurchaseOrderId,
    Guid ProductId,
    decimal ReceivedQty,
    string Unit,
    Guid LocationId,
    decimal UnitCost);
