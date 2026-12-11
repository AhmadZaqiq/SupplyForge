using System.Text.Json;
using SupplyForge.Integrations.Infrastructure.Outbox;
using SupplyForge.PlatformCore.Infrastructure.Application.Notifications;

namespace SupplyForge.Host.Integrations;

/// <summary>
/// SHP-023 notify leg: consumer for <c>ShipmentException</c> events (published
/// by Shipping when the overdue sweep flags a shipment Exception). Raises a
/// broadcast in-app notification through <see cref="NotificationRaiseService"/>
/// (the store write commits before any delivery side-channel, MOD-TXN-02).
/// Runs post-commit (TD-10, OUT-07); the dispatcher dedupes redelivery via the
/// inbox, and a crash-redelivery may duplicate the broadcast — accepted agent
/// default for P1 (no notification dedupe key exists in the store contract).
/// </summary>
public sealed class ShipmentExceptionNotificationConsumer : IOutboxConsumer
{
    private readonly NotificationRaiseService _raise;

    public string EventType => "ShipmentException";

    public ShipmentExceptionNotificationConsumer(NotificationRaiseService raise)
    {
        _raise = raise;
    }

    public async Task HandleAsync(
        OutboxEventEnvelope envelope,
        CancellationToken cancellationToken = default)
    {
        if (envelope.Version != 1)
        {
            throw new InvalidOperationException(
                $"Unsupported ShipmentException version {envelope.Version}.");
        }

        var payload = JsonSerializer.Deserialize<ShipmentExceptionPayload>(
            envelope.Payload, JsonOptions)
            ?? throw new InvalidOperationException("Unable to deserialize ShipmentException payload.");

        await _raise.RaiseAsync(
            "ShipmentException",
            $"Shipment {payload.Id} flagged Exception",
            payload.Reason,
            $"/api/v1/shipping/shipments/{payload.Id}",
            cancellationToken);
    }

    private sealed class ShipmentExceptionPayload
    {
        public Guid Id { get; set; }
        public Guid SalesOrderId { get; set; }
        public Guid BranchId { get; set; }
        public string Reason { get; set; } = string.Empty;
        public DateTimeOffset DetectedAt { get; set; }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };
}
