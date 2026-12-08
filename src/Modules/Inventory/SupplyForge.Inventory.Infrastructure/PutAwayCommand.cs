using System.Security.Cryptography;
using System.Text;
using SupplyForge.Inventory.Contracts.Receipt;
using SupplyForge.Inventory.Domain;

namespace SupplyForge.Inventory.Infrastructure;

/// <summary>
/// Production implementation of <see cref="IPutAwayCommand"/> (INB-060,
/// MOD-TXN-01, MOD-4). Posts a TransferOut from the source location and a
/// TransferIn to the destination Storage location through the single
/// <see cref="StockMovementPoster"/>, so StockBalance is updated for both
/// locations and WAC is preserved. The ambient session is owned by the caller
/// (Inbound PutawayService); this command only enlists in it and never commits.
/// </summary>
public sealed class PutAwayCommand : IPutAwayCommand
{
    private readonly StockMovementPoster _poster;

    public PutAwayCommand(StockMovementPoster poster)
    {
        _poster = poster;
    }

    public async Task PostPutawayAsync(
        Guid receiptLineId,
        Guid productId,
        Guid warehouseId,
        Guid fromLocationId,
        Guid toLocationId,
        Guid branchId,
        decimal putawayQty,
        decimal unitCost,
        string idempotencyKey,
        string? correlationId = null,
        CancellationToken cancellationToken = default)
    {
        // TransferOut at source WAC (poster overwrites UnitCost with the source WAC).
        var transferOut = new StockMovement
        {
            MovementId = Guid.NewGuid(),
            MovementType = StockMovement.MovementTypes.TransferOut,
            ProductId = productId,
            WarehouseId = warehouseId,
            LocationId = fromLocationId,
            Qty = -putawayQty,
            UnitCost = 0m,
            SourceDocumentType = "Putaway",
            SourceDocumentId = receiptLineId,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        await _poster.PostAsync(
            transferOut,
            $"{idempotencyKey}:out",
            ComputePayloadHash(transferOut),
            cancellationToken);

        // Source WAC was mutated onto the out-leg by the poster.
        decimal sourceWac = transferOut.UnitCost;

        // TransferIn at the source WAC into the destination Storage location.
        var transferIn = new StockMovement
        {
            MovementId = Guid.NewGuid(),
            MovementType = StockMovement.MovementTypes.TransferIn,
            ProductId = productId,
            WarehouseId = warehouseId,
            LocationId = toLocationId,
            Qty = putawayQty,
            UnitCost = sourceWac,
            SourceDocumentType = "Putaway",
            SourceDocumentId = receiptLineId,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        await _poster.PostAsync(
            transferIn,
            $"{idempotencyKey}:in",
            ComputePayloadHash(transferIn),
            cancellationToken);
    }

    private static string ComputePayloadHash(StockMovement movement)
    {
        string input = string.Format(
            "{0}|{1}|{2}|{3}|{4}|{5}|{6}|{7}",
            movement.MovementType,
            movement.ProductId,
            movement.WarehouseId,
            movement.LocationId,
            movement.Qty,
            movement.UnitCost,
            movement.SourceDocumentType,
            movement.SourceDocumentId);

        byte[] bytes = Encoding.UTF8.GetBytes(input);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}