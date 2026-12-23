using Microsoft.EntityFrameworkCore;
using SupplyForge.Integrations.Contracts.Outbox;
using SupplyForge.Integrations.Domain;
using SupplyForge.Integrations.Infrastructure.Data;

namespace SupplyForge.Integrations.Infrastructure.Outbox;

/// <summary>
/// OUT-03 / PLT-071: EF Core implementation of <see cref="IOutboxQuery"/>.
/// Reads dead-lettered outbox messages from <c>integrations.OutboxMessage</c>,
/// bounded and deterministically ordered. Projects only non-sensitive fields
/// — <c>PayloadJson</c> and <c>LastError</c> are never exposed (OUT-04 /
/// PLT-044).
/// </summary>
public sealed class OutboxQuery : IOutboxQuery
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 100;

    private readonly IntegrationsDbContext _db;

    public OutboxQuery(IntegrationsDbContext db)
    {
        _db = db;
    }

    public async Task<PagedResult<OutboxMessageDto>> GetDeadLetterAsync(
        int page, int pageSize, CancellationToken cancellationToken = default)
    {
        if (!Paging.IsValid(page, pageSize))
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize), pageSize,
                $"pageSize must be between 1 and {Paging.MaxPageSize}.");
        }

        var query = _db.OutboxMessages
            .AsNoTracking()
            .Where(x => x.Status == "DeadLetter");

        var totalCount = await query.CountAsync(cancellationToken);

        var items = await query
            .OrderByDescending(x => x.OccurredAt)
            .ThenBy(x => x.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(x => new OutboxMessageDto(
                x.Id,
                x.EventType,
                x.Version,
                x.OccurredAt,
                x.CorrelationId,
                x.CausationId,
                x.BranchId,
                x.AttemptCount,
                x.Status,
                x.NextAttemptAt))
            .ToListAsync(cancellationToken);

        return new PagedResult<OutboxMessageDto>(items, totalCount, page, pageSize);
    }

    public async Task<(string EventType, string? BranchId)?> GetOutboxMessageMetadataAsync(
        Guid messageId, CancellationToken cancellationToken = default)
    {
        var row = await _db.OutboxMessages
            .AsNoTracking()
            .Where(x => x.Id == messageId)
            .Select(x => new { x.EventType, x.BranchId })
            .FirstOrDefaultAsync(cancellationToken);

        return row is null ? null : (row.EventType, row.BranchId);
    }
}
