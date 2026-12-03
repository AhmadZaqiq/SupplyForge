using System.Text.Json;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.Integrations.Infrastructure.Outbox;

namespace SupplyForge.Host.Integrations;

/// <summary>
/// B1: Outbox consumer for ShipmentDispatched events (published by Fulfillment,
/// A4). Host project references all modules, so it can implement IOutboxConsumer
/// (which lives in Integrations.Infrastructure) without violating the acyclic
/// module dependency rule (MOD-5).
/// </summary>
public sealed class ShipmentDispatchedConsumer : IOutboxConsumer
{
    private readonly InvoiceGenerationService _generationService;

    public string EventType => "ShipmentDispatched";

    public ShipmentDispatchedConsumer(InvoiceGenerationService generationService)
    {
        _generationService = generationService;
    }

    public async Task HandleAsync(
        OutboxEventEnvelope envelope,
        CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.Deserialize<ShipmentDispatchedPayload>(envelope.Payload)
            ?? throw new InvalidOperationException("Unable to deserialize ShipmentDispatched payload.");

        await _generationService.CreateFromDispatchAsync(
            payload.DispatchId,
            payload.SalesOrderId,
            payload.BranchId,
            payload.CustomerId,
            cancellationToken);
    }

    private sealed class ShipmentDispatchedPayload
    {
        public Guid DispatchId { get; set; }
        public Guid SalesOrderId { get; set; }
        public Guid BranchId { get; set; }
        public Guid CustomerId { get; set; }
    }
}
