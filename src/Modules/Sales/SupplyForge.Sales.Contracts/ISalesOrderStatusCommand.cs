namespace SupplyForge.Sales.Contracts;

/// <summary>
/// Sales Order fulfillment-status advancement (SAL-031, MOD-2). Fulfillment
/// drives the Confirmed → In Fulfillment → Partially Shipped → Shipped
/// progression through this contract instead of touching Sales tables;
/// Shipping drives the final Shipped → Delivered step (SHP-031).
/// </summary>
public interface ISalesOrderStatusCommand
{
    /// <summary>
    /// Advances the order status to <paramref name="targetStatus"/> when the
    /// transition is legal (Confirmed→In Fulfillment→Partially Shipped/Shipped,
    /// and Shipped→Delivered for SHP-031).
    /// Re-advancing to the current status is an idempotent no-op. Idempotent
    /// by <paramref name="idempotencyKey"/>; joins the caller's ambient
    /// transaction when one is active (MOD-12).
    /// </summary>
    Task AdvanceFulfillmentStatusAsync(
        Guid salesOrderId,
        string targetStatus,
        string idempotencyKey,
        CancellationToken cancellationToken = default);
}
