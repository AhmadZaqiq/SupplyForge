using Microsoft.EntityFrameworkCore;
using SupplyForge.Shipping.Contracts;
using SupplyForge.Shipping.Domain;
using SupplyForge.Shipping.Infrastructure.Data;
using SupplyForge.Shared;

namespace SupplyForge.Shipping.Infrastructure;

/// <summary>
/// <see cref="IShipmentQuery"/> over the branch-filtered ShippingDbContext
/// (BRN-011…014 fail-closed: out-of-scope rows are invisible).
/// </summary>
public sealed class ShipmentQueryService : IShipmentQuery
{
    private readonly ShippingDbContext _db;

    public ShipmentQueryService(ShippingDbContext db)
    {
        _db = db;
    }

    public async Task<ShipmentDto?> GetShipmentAsync(
        Guid shipmentId,
        CancellationToken cancellationToken = default)
    {
        var shipment = await _db.Shipments
            .AsNoTracking()
            .Include(s => s.Lines)
            .FirstOrDefaultAsync(s => s.Id == shipmentId, cancellationToken);
        return shipment is null ? null : Map(shipment);
    }

    public async Task<PagedResult<ShipmentDto>> GetShipmentsBySalesOrderAsync(
        Guid salesOrderId,
        int page = Paging.DefaultPage,
        int pageSize = Paging.DefaultPageSize,
        CancellationToken cancellationToken = default)
    {
        if (!Paging.IsValid(page, pageSize))
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize),
                $"page must be >= {Paging.DefaultPage} and 1 <= pageSize <= {Paging.MaxPageSize}.");
        }

        var query = _db.Shipments
            .AsNoTracking()
            .Include(s => s.Lines)
            .Where(s => s.SalesOrderId == salesOrderId);

        var total = await query.CountAsync(cancellationToken);
        var shipments = await query
            .OrderBy(s => s.DispatchedAt)
            .ThenBy(s => s.CreatedAt)
            .ThenBy(s => s.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);
        return new PagedResult<ShipmentDto>(shipments.Select(Map).ToList(), total, page, pageSize);
    }

    public async Task<PagedResult<TrackingEventDto>> GetTimelineAsync(
        Guid shipmentId,
        int page = Paging.DefaultPage,
        int pageSize = Paging.DefaultPageSize,
        CancellationToken cancellationToken = default)
    {
        if (!Paging.IsValid(page, pageSize))
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize),
                $"page must be >= {Paging.DefaultPage} and 1 <= pageSize <= {Paging.MaxPageSize}.");
        }

        var query = _db.TrackingEvents
            .AsNoTracking()
            .Where(e => e.ShipmentId == shipmentId);

        var total = await query.CountAsync(cancellationToken);
        var events = await query
            .OrderBy(e => e.OccurredAt)
            .ThenBy(e => e.CreatedAt)
            .ThenBy(e => e.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);
        return new PagedResult<TrackingEventDto>(events
            .Select(e => new TrackingEventDto(
                e.Id, e.ShipmentId, e.OccurredAt, e.Location,
                e.CarrierCode, e.CarrierStatusCode, e.MappedStatus.ToString()))
            .ToList(), total, page, pageSize);
    }

    public async Task<IReadOnlyList<CarrierStatusMappingDto>> GetCarrierStatusMappingsAsync(
        CancellationToken cancellationToken = default)
    {
        var mappings = await _db.CarrierStatusMappings
            .AsNoTracking()
            .OrderBy(m => m.CarrierCode)
            .ThenBy(m => m.CarrierStatusCode)
            .ToListAsync(cancellationToken);
        return mappings
            .Select(m => new CarrierStatusMappingDto(
                m.Id, m.CarrierCode, m.CarrierStatusCode, m.CommonStatus.ToString()))
            .ToList();
    }

    private static ShipmentDto Map(Shipment shipment) => new(
        shipment.Id,
        shipment.DispatchId,
        shipment.SalesOrderId,
        shipment.BranchId,
        shipment.CustomerId,
        shipment.FulfillmentOrderId,
        shipment.CarrierId,
        shipment.TrackingNumber,
        shipment.Status.ToString(),
        shipment.DispatchedAt,
        shipment.ExpectedDeliveryDate,
        shipment.EstimatedCost,
        shipment.ActualCost,
        shipment.BillToCustomer,
        shipment.DeliveredAt,
        shipment.DeliveryProofName,
        shipment.DeliveryProofReference,
        shipment.DeliveryFailureReason,
        shipment.NextRetryDate,
        shipment.ExceptionReason,
        shipment.CancelReason,
        shipment.Lines
            .Select(l => new ShipmentLineDto(l.Id, l.SalesOrderLineId, l.ProductId, l.Qty))
            .ToList());
}
