using System.Security.Cryptography;
using System.Text;
using SupplyForge.Inventory.Contracts.Receipt;
using SupplyForge.Inventory.Domain;

namespace SupplyForge.Inventory.Infrastructure;

/// <summary>
/// Production implementation of <see cref="ISupplierReturnCommand"/> (INB-041,
/// MOD-TXN-01, MOD-4). Posts an outbound stock movement from the source
/// location (Quarantine or agreed) through the single
/// <see cref="StockMovementPoster"/>, so StockBalance is reduced and WAC is
/// applied exactly as for any other Inventory movement. The ambient session is
/// owned by the caller (Inbound SupplierReturnService); this command only
/// enlists in it and never commits.
/// </summary>
public sealed class SupplierReturnCommand : ISupplierReturnCommand
{
    private readonly StockMovementPoster _poster;

    public SupplierReturnCommand(StockMovementPoster poster)
    {
        _poster = poster;
    }

    public Task PostReturnAsync(
        Guid supplierReturnId,
        Guid supplierReturnLineId,
        Guid productId,
        Guid warehouseId,
        Guid fromLocationId,
        Guid branchId,
        decimal returnQty,
        decimal unitCost,
        string idempotencyKey,
        string? correlationId = null,
        CancellationToken cancellationToken = default)
    {
        // Outbound movement: negative qty (INV-040). The poster applies WAC
        // (Issue path) and writes the cost used back onto UnitCost.
        var movement = new StockMovement
        {
            MovementId = Guid.NewGuid(),
            MovementType = StockMovement.MovementTypes.Issue,
            ProductId = productId,
            WarehouseId = warehouseId,
            LocationId = fromLocationId,
            Qty = -returnQty,
            UnitCost = unitCost,
            SourceDocumentType = "SupplierReturn",
            SourceDocumentId = supplierReturnId,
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