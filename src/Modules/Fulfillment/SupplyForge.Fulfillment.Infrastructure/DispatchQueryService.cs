using Microsoft.EntityFrameworkCore;
using SupplyForge.Fulfillment.Contracts;
using SupplyForge.Fulfillment.Infrastructure.Data;
using SupplyForge.MasterData.Contracts.Customer;
using SupplyForge.MasterData.Contracts.Product;
using SupplyForge.MasterData.Contracts.Warehouse;
using SupplyForge.Sales.Contracts;
using SupplyForge.Shipping.Contracts;

namespace SupplyForge.Fulfillment.Infrastructure;

/// <summary>
/// Read side for dispatch notes (FUL-034). Assembles a read-only
/// <see cref="DispatchNoteDto"/> from existing dispatch records and
/// cross-module query contracts. No writes, no stock mutations.
/// Branch isolation is fail-closed via the EF global query filter on
/// <see cref="FulfillmentDbContext"/> (BRN-011…014).
/// </summary>
public sealed class DispatchQueryService : IDispatchQuery
{
    private readonly FulfillmentDbContext _db;
    private readonly ISalesOrderQuery _salesOrderQuery;
    private readonly ICustomerQuery _customerQuery;
    private readonly IProductQuery _productQuery;
    private readonly IWarehouseQuery _warehouseQuery;
    private readonly ICarrierQuery? _carrierQuery;

    public DispatchQueryService(
        FulfillmentDbContext db,
        ISalesOrderQuery salesOrderQuery,
        ICustomerQuery customerQuery,
        IProductQuery productQuery,
        IWarehouseQuery warehouseQuery,
        ICarrierQuery? carrierQuery = null)
    {
        _db = db;
        _salesOrderQuery = salesOrderQuery;
        _customerQuery = customerQuery;
        _productQuery = productQuery;
        _warehouseQuery = warehouseQuery;
        _carrierQuery = carrierQuery;
    }

    public async Task<DispatchNoteDto?> GetDispatchAsync(
        Guid dispatchId,
        CancellationToken cancellationToken = default)
    {
        var dispatch = await _db.Dispatches
            .AsNoTracking()
            .Include(d => d.Lines)
            .FirstOrDefaultAsync(d => d.Id == dispatchId, cancellationToken);

        if (dispatch is null)
        {
            return null;
        }

        var order = await _db.FulfillmentOrders
            .AsNoTracking()
            .FirstOrDefaultAsync(o => o.Id == dispatch.FulfillmentOrderId, cancellationToken);

        var salesOrder = await _salesOrderQuery.GetSalesOrderAsync(dispatch.SalesOrderId, cancellationToken);
        var customer = dispatch.CustomerId is { } customerId
            ? await _customerQuery.GetCustomerAsync(customerId, cancellationToken)
            : null;
        var warehouseDtos = await _warehouseQuery.GetWarehousesByBranchAsync(dispatch.BranchId, cancellationToken);
        var warehouse = order is not null
            ? warehouseDtos.FirstOrDefault(w => w.Id == order.WarehouseId)
            : null;

        var lines = new List<DispatchNoteLineDto>();
        foreach (var line in dispatch.Lines.OrderBy(l => l.Id))
        {
            var product = await _productQuery.GetProductAsync(line.ProductId, cancellationToken);
            lines.Add(new DispatchNoteLineDto(
                line.SalesOrderLineId,
                line.ProductId,
                product?.Code,
                product?.Name,
                line.Qty));
        }

        string? carrierCode = null;
        string? carrierName = null;
        if (dispatch.CarrierId is { } carrierId && _carrierQuery is not null)
        {
            var carrier = await _carrierQuery.GetCarrierAsync(carrierId, cancellationToken);
            carrierCode = carrier?.Code;
            carrierName = carrier?.Name;
        }

        return new DispatchNoteDto(
            dispatch.Id,
            dispatch.Id.ToString("N")[..8].ToUpperInvariant(),
            dispatch.DispatchedAt,
            dispatch.Status,
            dispatch.CustomerId,
            customer?.Code,
            customer?.Name,
            dispatch.SalesOrderId,
            salesOrder?.OrderNumber,
            order?.WarehouseId ?? Guid.Empty,
            warehouse?.Code,
            warehouse?.Name,
            dispatch.CarrierId,
            carrierCode,
            carrierName,
            dispatch.TrackingNumber,
            dispatch.DispatchedByUserId,
            lines);
    }
}
