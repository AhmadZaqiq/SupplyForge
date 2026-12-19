using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Integrations.Infrastructure.Outbox;
using SupplyForge.Reporting.Contracts;
using SupplyForge.Reporting.Infrastructure.Data;

namespace SupplyForge.Reporting.Infrastructure.Consumers;

/// <summary>
/// Consumes InvoiceGenerationFailed outbox events published by Finance when
/// invoice generation fails (RPT-006). Increments FailureCount for the dispatch
/// and sets Status=Failed. Applied only when event.AttemptNumber >
/// stored LastAttemptNumber (stale/duplicate guard).
/// </summary>
public sealed class InvoiceGenerationFailedConsumer : IOutboxConsumer
{
    private readonly ReportingDbContext _db;

    public string EventType => "InvoiceGenerationFailed";

    public InvoiceGenerationFailedConsumer(ReportingDbContext db)
    {
        _db = db;
    }

    public async Task HandleAsync(
        OutboxEventEnvelope envelope,
        CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.Deserialize<InvoiceGenerationFailedV1>(envelope.Payload)
            ?? throw new InvalidOperationException("Unable to deserialize InvoiceGenerationFailed payload.");

        var summary = await _db.InvoiceGenerationSummaries
            .FirstOrDefaultAsync(x => x.DispatchId == payload.DispatchId, cancellationToken);

        if (summary is not null && payload.AttemptNumber <= summary.LastAttemptNumber)
        {
            // Duplicate or stale delivery — idempotent no-op.
            return;
        }

        if (summary is null)
        {
            _db.InvoiceGenerationSummaries.Add(new Domain.InvoiceGenerationSummary
            {
                DispatchId = payload.DispatchId,
                Status = "Failed",
                FailureCount = 1,
                LastAttemptNumber = payload.AttemptNumber,
                BranchId = payload.BranchId,
                CustomerId = payload.CustomerId,
            });
        }
        else
        {
            summary.Status = "Failed";
            summary.FailureCount++;
            summary.LastAttemptNumber = payload.AttemptNumber;
        }

        var meta = await _db.ReportMetadata
            .FirstOrDefaultAsync(x => x.ReportName == "InvoiceGenerationSummary", cancellationToken);
        if (meta is null)
        {
            _db.ReportMetadata.Add(new Domain.ReportMetadata
            {
                ReportName = "InvoiceGenerationSummary",
                LastUpdatedAt = DateTimeOffset.UtcNow,
            });
        }
        else
        {
            meta.LastUpdatedAt = DateTimeOffset.UtcNow;
        }

        await _db.SaveChangesAsync(cancellationToken);
    }
}
