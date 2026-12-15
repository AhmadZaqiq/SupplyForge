using System.Text.Json;
using SupplyForge.Finance.Contracts.InvoiceGeneration;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.Integrations.Infrastructure.Outbox;

namespace SupplyForge.Host.Integrations;

/// <summary>
/// B1: Outbox consumer for ShipmentDispatched events (published by Fulfillment,
/// A4). Host project references all modules, so it can implement IOutboxConsumer
/// (which lives in Integrations.Infrastructure) without violating the acyclic
/// module dependency rule (MOD-5).
/// FIN-020 (P1B): enriched payload lines (dispatched qty + frozen SO prices,
/// owner D4) are forwarded as the invoice-generation dispatch snapshot.
/// Pre-enrichment (legacy) payloads — no Lines, or lines without price
/// fields — forward a null snapshot: the generation row is still created
/// with no snapshot and handling does not fail (D4 condition).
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

        IReadOnlyList<DispatchLineSnapshot>? snapshot = null;
        if (payload.Lines is { Count: > 0 } lines
            && lines.All(l => l.UnitPrice is not null && l.Discount is not null && l.TaxRate is not null
                && l.SalesOrderQty is not null && l.SalesOrderNetAmount is not null
                && l.SalesOrderTaxAmount is not null && l.SalesOrderTotalAmount is not null))
        {
            snapshot = lines.Select(l => new DispatchLineSnapshot(
                l.SalesOrderLineId,
                l.ProductId,
                l.Qty,
                l.UnitPrice!.Value,
                l.Discount!.Value,
                l.TaxRate!.Value,
                l.SalesOrderQty!.Value,
                l.SalesOrderNetAmount!.Value,
                l.SalesOrderTaxAmount!.Value,
                l.SalesOrderTotalAmount!.Value)).ToList();
        }

        var generationId = await _generationService.CreateFromDispatchAsync(
            payload.DispatchId,
            payload.SalesOrderId,
            payload.BranchId,
            payload.CustomerId,
            snapshot,
            payload.DispatchedAt,
            cancellationToken);

        // FIN-020 INC3: process inline; dispatcher redelivery is safe
        // (create replays, process is per-attempt idempotent). Legacy
        // snapshot-less rows return normally (AwaitingInvoice, D4/D11).
        await _generationService.ProcessGenerationAsync(generationId, cancellationToken);
    }

    private sealed class ShipmentDispatchedPayload
    {
        public Guid DispatchId { get; set; }
        public Guid SalesOrderId { get; set; }
        public Guid BranchId { get; set; }
        public Guid CustomerId { get; set; }

        /// <summary>Enriched payload: dispatch time (FIN-020 D4; used from INC3).</summary>
        public DateTimeOffset? DispatchedAt { get; set; }

        /// <summary>Null on pre-enrichment payloads (legacy events, D4).</summary>
        public List<ShipmentDispatchLine>? Lines { get; set; }
    }

    private sealed class ShipmentDispatchLine
    {
        public Guid SalesOrderLineId { get; set; }
        public Guid ProductId { get; set; }
        public decimal Qty { get; set; }

        /// <summary>Null on pre-enrichment payloads (legacy events, D4).</summary>
        public decimal? UnitPrice { get; set; }

        /// <summary>Null on pre-enrichment payloads (legacy events, D4).</summary>
        public decimal? Discount { get; set; }

        /// <summary>Null on pre-enrichment payloads (legacy events, D4).</summary>
        public decimal? TaxRate { get; set; }

        /// <summary>Null on pre-INC3 payloads (legacy for snapshot purposes, D4).</summary>
        public decimal? SalesOrderQty { get; set; }

        /// <summary>Null on pre-INC3 payloads (legacy for snapshot purposes, D4).</summary>
        public decimal? SalesOrderNetAmount { get; set; }

        /// <summary>Null on pre-INC3 payloads (legacy for snapshot purposes, D4).</summary>
        public decimal? SalesOrderTaxAmount { get; set; }

        /// <summary>Null on pre-INC3 payloads (legacy for snapshot purposes, D4).</summary>
        public decimal? SalesOrderTotalAmount { get; set; }
    }
}
