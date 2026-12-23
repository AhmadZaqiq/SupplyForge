using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Integrations.Infrastructure.Outbox;
using SupplyForge.Inventory.Contracts.Incoming;
using SupplyForge.Reporting.Domain;
using SupplyForge.Reporting.Infrastructure.Data;

namespace SupplyForge.Reporting.Infrastructure.Consumers;

/// <summary>
/// PRC-060: consumes PurchaseOrderSent outbox events published by Procurement
/// and maintains a per-PO-line comparison of promised vs actual dates,
/// quantities, and quoted vs invoiced price. ActualDate/InvoicedQty/
/// InvoicedPrice are updated by subsequent receipt/invoice events (future
/// consumers); this consumer initializes the row from the Sent event.
/// </summary>
public sealed class PurchaseOrderComparisonConsumer : IOutboxConsumer
{
    private readonly ReportingDbContext _db;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public string EventType => "PurchaseOrderSent";

    public PurchaseOrderComparisonConsumer(ReportingDbContext db)
    {
        _db = db;
    }

    public async Task HandleAsync(
        OutboxEventEnvelope envelope,
        CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.Deserialize<PurchaseOrderSentV1>(envelope.Payload, JsonOptions)
            ?? throw new InvalidOperationException("Unable to deserialize PurchaseOrderSent payload.");

        foreach (var line in payload.Lines)
        {
            var existing = await _db.PurchaseOrderComparisons
                .FirstOrDefaultAsync(x => x.PurchaseOrderId == payload.PoId && x.ProductId == line.ProductId, cancellationToken);

            if (existing is null)
            {
                _db.PurchaseOrderComparisons.Add(new PurchaseOrderComparison
                {
                    PurchaseOrderId = payload.PoId,
                    ProductId = line.ProductId,
                    BranchId = Guid.Parse(payload.BranchId),
                    OrderedQty = line.OrderedQty,
                    ReceivedQty = line.ReceivedQty,
                    PromisedDate = payload.ExpectedDate,
                    QuotedPrice = line.UnitPrice,
                });
            }
            else
            {
                // Idempotent replay: update mutable fields, preserve actual/invoiced
                // data set by later events.
                existing.OrderedQty = line.OrderedQty;
                existing.ReceivedQty = line.ReceivedQty;
                existing.PromisedDate = payload.ExpectedDate;
                existing.QuotedPrice = line.UnitPrice;
            }
        }

        await _db.SaveChangesAsync(cancellationToken);
    }
}
