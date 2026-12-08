using System.Security.Cryptography;
using System.Text;
using SupplyForge.Inventory.Contracts.Receipt;
using SupplyForge.Inventory.Domain;

namespace SupplyForge.Inventory.Infrastructure;

/// <summary>
/// Production implementation of <see cref="IInventoryReceiptCommand"/> (INB-025,
/// MOD-TXN-01, MOD-4). Posts a Receipt stock movement through the single
/// <see cref="StockMovementPoster"/> so StockBalance and ProductCost (WAC) are
/// updated exactly as for any other Inventory movement. The ambient session is
/// owned by the caller (Inbound GoodsReceiptService); this command only enlists
/// in it and never commits.
/// </summary>
public sealed class InventoryReceiptCommand : IInventoryReceiptCommand
{
    private readonly StockMovementPoster _poster;

    public InventoryReceiptCommand(StockMovementPoster poster)
    {
        _poster = poster;
    }

    public Task PostReceiptAsync(
        Guid receiptId,
        Guid receiptLineId,
        Guid productId,
        Guid warehouseId,
        Guid locationId,
        Guid branchId,
        decimal receivedQty,
        decimal unitCost,
        string idempotencyKey,
        string? correlationId = null,
        CancellationToken cancellationToken = default)
    {
        var movement = new StockMovement
        {
            MovementId = Guid.NewGuid(),
            MovementType = StockMovement.MovementTypes.Receipt,
            ProductId = productId,
            WarehouseId = warehouseId,
            LocationId = locationId,
            Qty = receivedQty,
            UnitCost = unitCost,
            SourceDocumentType = "GoodsReceipt",
            SourceDocumentId = receiptId,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        string hash = ComputePayloadHash(movement);
        return _poster.PostAsync(movement, idempotencyKey, hash, cancellationToken);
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