namespace SupplyForge.Sales.Contracts;

/// <summary>
/// Read-only query contract for Sales Orders (MOD-2). Other modules read a Sales
/// Order through this contract instead of referencing the Sales implementation.
/// </summary>
public interface ISalesOrderQuery
{
    /// <summary>
    /// Returns the order's current status and total, or null if it does not exist
    /// or is outside the caller's branch scope.
    /// </summary>
    Task<SalesOrderSummaryDto?> GetSalesOrderAsync(
        Guid salesOrderId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the full order with its lines (SAL-030), or null if it does not
    /// exist or is outside the caller's branch scope.
    /// </summary>
    Task<SalesOrderDetailDto?> GetSalesOrderDetailAsync(
        Guid salesOrderId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Read-only Sales Order summary for cross-module reads (MOD-2).
/// </summary>
public sealed record SalesOrderSummaryDto(
    Guid Id,
    string? OrderNumber,
    Guid BranchId,
    Guid CustomerId,
    string Status,
    decimal GrandTotal);

/// <summary>
/// Read-only Sales Order detail (SAL-030) for order-entry and retrieval.
/// </summary>
public sealed record SalesOrderDetailDto(
    Guid Id,
    string? OrderNumber,
    Guid BranchId,
    Guid CustomerId,
    Guid? BillingAddressId,
    Guid? ShippingAddressId,
    string? Terms,
    DateTimeOffset? RequestedDelivery,
    string? Notes,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? UpdatedAt,
    IReadOnlyList<SalesOrderLineDto> Lines);

/// <summary>
/// Read-only Sales Order line (SAL-030, SAL-020, SAL-023).
/// </summary>
public sealed record SalesOrderLineDto(
    Guid Id,
    Guid ProductId,
    decimal Qty,
    string Unit,
    decimal UnitPrice,
    decimal Discount,
    decimal TaxRate,
    decimal NetAmount,
    decimal TaxAmount,
    decimal TotalAmount);