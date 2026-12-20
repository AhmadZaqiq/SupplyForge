using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SupplyForge.Inbound.Domain;
using SupplyForge.Inbound.Infrastructure.Data;
using SupplyForge.Inventory.Contracts.Receipt;
using SupplyForge.MasterData.Contracts.Location;
using SupplyForge.MasterData.Contracts.Warehouse;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;

namespace SupplyForge.Inbound.Infrastructure.Services;

/// <summary>
/// Domain service for putaway (INB-060). Moves accepted or no-inspection
/// received stock from a source location (Receiving or Quarantine) to a
/// Storage location within the same warehouse. Posts TransferOut + TransferIn
/// stock movements through the Inventory <see cref="IPutAwayCommand"/> and
/// tracks putaway quantity on the goods receipt line.
/// </summary>
public sealed class PutawayService
{
    private readonly InboundDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly ICorrelationIdProvider _correlationIdProvider;
    private readonly IIdempotencyStore _idempotency;
    private readonly IDbSessionFactory _sessionFactory;
    private readonly IBranchGuard _branchGuard;
    private readonly IAuditWriter _audit;
    private readonly ILocationQuery _locationQuery;
    private readonly IPutAwayCommand _putAwayCommand;
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly ICurrentBranchScope? _currentBranchScope;

    public PutawayService(
        InboundDbContext db,
        ICurrentUser currentUser,
        ICorrelationIdProvider correlationIdProvider,
        IIdempotencyStore idempotency,
        IDbSessionFactory sessionFactory,
        IBranchGuard branchGuard,
        IAuditWriter audit,
        ILocationQuery locationQuery,
        IPutAwayCommand putAwayCommand,
        IServiceScopeFactory? scopeFactory = null,
        ICurrentBranchScope? currentBranchScope = null)
    {
        _db = db;
        _currentUser = currentUser;
        _correlationIdProvider = correlationIdProvider;
        _idempotency = idempotency;
        _sessionFactory = sessionFactory;
        _branchGuard = branchGuard;
        _audit = audit;
        _locationQuery = locationQuery;
        _putAwayCommand = putAwayCommand;
        _scopeFactory = scopeFactory;
        _currentBranchScope = currentBranchScope;
    }

    /// <summary>
    /// Puts away eligible quantity from a goods receipt line to Storage (INB-060).
    /// Eligibility:
    ///   - No inspection required: GR status = Received, eligible qty = ReceivedQty
    ///   - Inspection required: GR status = Completed, eligible qty = AcceptedQty
    /// Partial putaway is supported; remaining eligible qty can be put away later.
    /// Idempotent by <paramref name="idempotencyKey"/>.
    /// </summary>
    public Task PutawayAsync(
        Guid goodsReceiptLineId,
        Guid storageLocationId,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        // D-14 §6 / brief §15 defect #2 remediation: whole-operation 1205 retry
        // in a fresh scope (this service owns the TXN enlisting the poster).
        if (_scopeFactory is null)
        {
            return PutawayOnceAsync(goodsReceiptLineId, storageLocationId, idempotencyKey, ct);
        }

        // Attempt 0 runs in the ambient scope (happy-path semantics unchanged);
        // only a genuine 1205 replay runs fresh-scope, where the victim
        // context's tracked entities must not be reused (D-14 §6).
        return DeadlockRetry.RunAsync(async (attempt, token) =>
        {
            if (attempt == 0)
            {
                await PutawayOnceAsync(goodsReceiptLineId, storageLocationId, idempotencyKey, token);
                return;
            }

            using var scope = _scopeFactory.CreateScope();
            BranchScopePropagation.Apply(scope.ServiceProvider, _currentBranchScope);
            var self = scope.ServiceProvider.GetRequiredService<PutawayService>();
            await self.PutawayOnceAsync(goodsReceiptLineId, storageLocationId, idempotencyKey, token);
        }, IsDeadlockVictim, DeadlockRetry.DefaultMaxRetries, ct);
    }

    private static bool IsDeadlockVictim(Exception ex) =>
        ex is SqlException { Number: 1205 }
        || (ex.InnerException is SqlException { Number: 1205 });

    private async Task PutawayOnceAsync(
        Guid goodsReceiptLineId,
        Guid storageLocationId,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey(idempotencyKey);
        string hash = ComputeIdHash(goodsReceiptLineId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on putaway (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this idempotency key (IDEM-05).");
        }

        GoodsReceiptLine? line = await _db.GoodsReceiptLines
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(l => l.Id == goodsReceiptLineId, ct);
        if (line is null)
        {
            throw new InvalidOperationException("Goods receipt line not found (INB-060).");
        }

        GoodsReceipt? gr = await _db.GoodsReceipts
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(g => g.Id == line.GoodsReceiptId, ct);
        if (gr is null)
        {
            throw new InvalidOperationException("Goods receipt not found for line (INB-060).");
        }

        _branchGuard.RequireAccess(gr.BranchId);

        // Validate the target Storage location exists, is active, not blocked,
        // and belongs to the same warehouse (INV-100, BRN-012).
        var locationInfos = await _locationQuery.GetLocationInfosAsync(
            new[] { storageLocationId }, ct);
        if (!locationInfos.TryGetValue(storageLocationId, out var storageInfo))
        {
            throw new InvalidOperationException(
                $"Storage location {storageLocationId} does not exist (INV-100, INB-060).");
        }
        if (storageInfo.Type != LocationTypes.Storage)
        {
            throw new InvalidOperationException(
                $"Location {storageLocationId} is type '{storageInfo.Type}', not Storage (INB-060).");
        }
        if (!storageInfo.IsActive)
        {
            throw new InvalidOperationException(
                $"Storage location {storageLocationId} is inactive (INV-100, INB-060).");
        }
        if (storageInfo.IsBlocked)
        {
            throw new InvalidOperationException(
                $"Storage location {storageLocationId} is blocked (INV-100, INB-060).");
        }
        if (storageInfo.WarehouseId != gr.WarehouseId)
        {
            throw new InvalidOperationException(
                $"Storage location {storageLocationId} belongs to warehouse {storageInfo.WarehouseId}, not {gr.WarehouseId} (BRN-012, INB-060).");
        }

        // Validate the source location exists and belongs to the same warehouse.
        var sourceInfos = await _locationQuery.GetLocationInfosAsync(
            new[] { line.LocationId }, ct);
        if (!sourceInfos.TryGetValue(line.LocationId, out var sourceInfo))
        {
            throw new InvalidOperationException(
                $"Source location {line.LocationId} does not exist (INV-100, INB-060).");
        }
        if (sourceInfo.WarehouseId != gr.WarehouseId)
        {
            throw new InvalidOperationException(
                $"Source location {line.LocationId} belongs to warehouse {sourceInfo.WarehouseId}, not {gr.WarehouseId} (BRN-012, INB-060).");
        }

        // Determine eligible putaway quantity based on GR status.
        decimal eligibleQty;

        if (gr.Status == GoodsReceiptStatus.Received)
        {
            // No inspection required: all received qty is eligible for putaway.
            eligibleQty = line.ReceivedQty;
        }
        else if (gr.Status == GoodsReceiptStatus.Completed)
        {
            // Inspection completed: only accepted qty is eligible; rejected stays in Quarantine.
            eligibleQty = line.AcceptedQty;
        }
        else
        {
            throw new InvalidOperationException(
                $"Goods receipt status '{gr.Status}' is not eligible for putaway (INB-060). " +
                "Putaway requires Received (no inspection) or Completed (inspection passed).");
        }

        // INB-060: compute pending putaway quantity.
        decimal pendingPutawayQty = eligibleQty - line.PutawayQty;
        if (pendingPutawayQty <= 0m)
        {
            // Nothing left to put away.
            await session.CommitAsync(ct);
            return;
        }

        // Post putaway via Inventory contract: TransferOut from source + TransferIn to Storage.
        await _putAwayCommand.PostPutawayAsync(
            receiptLineId: line.Id,
            productId: line.ProductId,
            warehouseId: gr.WarehouseId,
            fromLocationId: line.LocationId,
            toLocationId: storageLocationId,
            branchId: gr.BranchId,
            putawayQty: pendingPutawayQty,
            unitCost: line.UnitCost,
            idempotencyKey: key,
            correlationId: _correlationIdProvider.GetCorrelationId(),
            ct);

        // Update putaway tracking on the goods receipt line.
        line.PutawayQty += pendingPutawayQty;
        line.PutawayLocationId = storageLocationId;
        if (line.PutawayQty >= eligibleQty)
        {
            line.IsPutawayComplete = true;
        }

        await _db.SaveChangesAsync(ct);

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "GoodsReceiptLinePutaway",
            entityType: "GoodsReceiptLine",
            entityId: line.Id.ToString(),
            branchId: gr.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    private string BuildKey(string idempotencyKey)
    {
        string userId = _currentUser.UserId?.ToString() ?? "anonymous";
        return $"putaway:{userId}:{idempotencyKey}";
    }

    private static string ComputeIdHash(Guid id) => Hash(id.ToString());

    private static string Hash(string input)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(input);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}
