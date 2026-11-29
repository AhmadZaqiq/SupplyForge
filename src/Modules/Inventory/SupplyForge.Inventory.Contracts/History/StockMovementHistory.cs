namespace SupplyForge.Inventory.Contracts.History;

public record StockMovementHistoryEntry(
    Guid MovementId,
    string MovementType,
    Guid ProductId,
    Guid WarehouseId,
    Guid LocationId,
    Guid BranchId,
    decimal Qty,
    decimal UnitCost,
    string SourceDocumentType,
    Guid? SourceDocumentId,
    DateTimeOffset CreatedAt);

public record StockMovementHistoryQuery(
    Guid? ProductId = null,
    Guid? WarehouseId = null,
    Guid? LocationId = null,
    Guid? BranchId = null,
    string? SourceDocumentType = null,
    Guid? SourceDocumentId = null,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null,
    int Skip = 0,
    int Take = 100);

public record StockMovementHistoryResult(
    IReadOnlyList<StockMovementHistoryEntry> Items,
    int TotalCount);

public interface IStockMovementHistoryService
{
    Task<StockMovementHistoryResult> QueryAsync(StockMovementHistoryQuery query, CancellationToken cancellationToken = default);
}
