using System.Text.Json;
using SupplyForge.Integrations.Infrastructure.Outbox;
using SupplyForge.Shipping.Infrastructure;

namespace SupplyForge.Host.Integrations;

/// <summary>
/// SHP-010: Outbox consumer for ShipmentDispatched events (published by
/// Fulfillment, A4/FUL-032). Host project references all modules, so it can
/// implement <see cref="IOutboxConsumer"/> (which lives in
/// Integrations.Infrastructure) without violating the acyclic module
/// dependency rule (MOD-5). Runs post-commit (TD-10, OUT-07): the dispatcher
/// retries failures with backoff and dead-letters poison after the attempt
/// budget — the service is idempotent by DispatchId, so redelivery is safe.
/// A second consumer on the same event type (Finance invoice generation)
/// runs independently under the same dispatcher.
/// </summary>
public sealed class ShippingDispatchedConsumer : IOutboxConsumer
{
    private readonly ShipmentService _shipmentService;

    public string EventType => "ShipmentDispatched";

    public ShippingDispatchedConsumer(ShipmentService shipmentService)
    {
        _shipmentService = shipmentService;
    }

    public async Task HandleAsync(
        OutboxEventEnvelope envelope,
        CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.Deserialize<ShipmentDispatchedPayload>(envelope.Payload)
            ?? throw new InvalidOperationException("Unable to deserialize ShipmentDispatched payload.");

        var command = new ShipmentDispatchCommand(
            envelope.Version,
            payload.DispatchId,
            payload.SalesOrderId,
            payload.BranchId,
            payload.CustomerId,
            payload.FulfillmentOrderId,
            payload.CarrierId,
            payload.TrackingNumber,
            envelope.OccurredAt,
            payload.Lines
                .Select(l => new ShipmentDispatchLine(l.SalesOrderLineId, l.ProductId, l.Qty))
                .ToList());

        await _shipmentService.CreateFromDispatchAsync(command, cancellationToken);
    }

    private sealed class ShipmentDispatchedPayload
    {
        public Guid DispatchId { get; set; }
        public Guid SalesOrderId { get; set; }
        public Guid BranchId { get; set; }
        public Guid CustomerId { get; set; }
        public Guid FulfillmentOrderId { get; set; }
        public Guid? CarrierId { get; set; }
        public string? TrackingNumber { get; set; }
        public List<ShipmentDispatchedLine> Lines { get; set; } = [];
    }

    private sealed class ShipmentDispatchedLine
    {
        public Guid SalesOrderLineId { get; set; }
        public Guid ProductId { get; set; }
        public decimal Qty { get; set; }
    }
}
