using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Integrations.Infrastructure.Outbox;
using SupplyForge.Reporting.Contracts;
using SupplyForge.Reporting.Infrastructure.Data;

namespace SupplyForge.Reporting.Infrastructure.Consumers;

/// <summary>
/// Consumes InvoiceIssued outbox events published by Finance on successful
/// invoice generation. Resets FailureCount to 0 for the dispatch and sets
/// Status=Succeeded (RPT-006 state machine). Applied only when
/// event.AttemptNumber > stored LastAttemptNumber (stale/duplicate guard).
/// </summary>
public sealed class InvoiceIssuedConsumer : IOutboxConsumer
{
    private readonly ReportingDbContext _db;

    public string EventType => "InvoiceIssued";

    public InvoiceIssuedConsumer(ReportingDbContext db)
    {
        _db = db;
    }

    public async Task HandleAsync(
        OutboxEventEnvelope envelope,
        CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.Deserialize<InvoiceIssuedV1>(envelope.Payload)
            ?? throw new InvalidOperationException("Unable to deserialize InvoiceIssued payload.");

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
                Status = "Succeeded",
                FailureCount = 0,
                LastAttemptNumber = payload.AttemptNumber,
                BranchId = payload.BranchId,
                CustomerId = payload.CustomerId,
            });
        }
        else
        {
            summary.Status = "Succeeded";
            summary.FailureCount = 0;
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
