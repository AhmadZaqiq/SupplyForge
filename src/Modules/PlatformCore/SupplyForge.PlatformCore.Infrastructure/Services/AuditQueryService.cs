using Microsoft.EntityFrameworkCore;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Data;
using SupplyForge.Shared.Auditing;

namespace SupplyForge.PlatformCore.Infrastructure.Services;

/// <summary>
/// PLT-041/PLT-045 audit search over the PlatformCore-owned
/// <c>AuditLog</c> table (MOD-1: same module owns the table it reads).
/// Branch isolation mirrors <c>StockMovementHistoryService</c>: a
/// caller-supplied branch outside scope is rejected <i>before</i> any row
/// is touched (BRN-012 → 404 semantics, no existence leak); a branch-scoped
/// caller sees only its accessible branches; company-wide/system scope is
/// unrestricted; no scope fails closed (BRN-001…014, Q-E). Details are
/// re-redacted on read (PLT-044) as defense-in-depth on top of the writer's
/// redaction. Paging follows PLT-076 with the INV-013 conventions
/// (default/clamped page size, deterministic ordering).
/// </summary>
public sealed class AuditQueryService : IAuditQuery
{
    private readonly PlatformCoreDbContext _db;
    private readonly ICurrentBranchScope _branchScope;
    private readonly IBranchGuard _branchGuard;

    public AuditQueryService(
        PlatformCoreDbContext db,
        ICurrentBranchScope branchScope,
        IBranchGuard branchGuard)
    {
        _db = db;
        _branchScope = branchScope;
        _branchGuard = branchGuard;
    }

    public async Task<AuditLogPageResult> SearchAsync(
        AuditLogQuery query,
        CancellationToken cancellationToken = default)
    {
        if (query is null) throw new ArgumentNullException(nameof(query));
        if (query.Page < 1)
            throw new ArgumentOutOfRangeException(nameof(query.Page), "Page must be >= 1.");

        int pageSize = query.PageSize <= 0
            ? AuditLogQuery.DefaultPageSizeValue
            : Math.Min(query.PageSize, AuditLogQuery.MaxPageSizeValue);

        var q = _db.AuditLogs.AsNoTracking();

        // Branch authorization: never trust a caller-supplied BranchId
        // without validation (BRN-003/BRN-012), and restrict unscoped
        // searches to the caller's accessible branches (fail closed when
        // the accessible set is empty — NoBranchScope sees nothing).
        if (query.BranchId.HasValue)
        {
            _branchGuard.RequireAccess(query.BranchId.Value);
            q = q.Where(a => a.BranchId == query.BranchId.Value.ToString());
        }
        else if (!_branchScope.IsSystem && !_branchScope.IsCompanyWide)
        {
            var accessibleBranchIds = _branchScope.GetAccessibleBranchIds()
                .Select(branchId => branchId.ToString())
                .ToList();
            q = q.Where(a => a.BranchId != null && accessibleBranchIds.Contains(a.BranchId));
        }

        if (!string.IsNullOrWhiteSpace(query.ActorId))
            q = q.Where(a => a.ActorId == query.ActorId);
        if (!string.IsNullOrWhiteSpace(query.ActorType))
            q = q.Where(a => a.ActorType == query.ActorType);
        if (!string.IsNullOrWhiteSpace(query.EntityType))
            q = q.Where(a => a.EntityType == query.EntityType);
        if (!string.IsNullOrWhiteSpace(query.EntityId))
            q = q.Where(a => a.EntityId == query.EntityId);
        if (!string.IsNullOrWhiteSpace(query.Action))
            q = q.Where(a => a.Action == query.Action);
        if (!string.IsNullOrWhiteSpace(query.CorrelationId))
            q = q.Where(a => a.CorrelationId == query.CorrelationId);
        if (query.From.HasValue) q = q.Where(a => a.OccurredAt >= query.From.Value);
        if (query.To.HasValue) q = q.Where(a => a.OccurredAt <= query.To.Value);

        int totalCount = await q.CountAsync(cancellationToken);

        var items = await q
            .OrderByDescending(a => a.OccurredAt)
            .ThenByDescending(a => a.Id)
            .Skip((query.Page - 1) * pageSize)
            .Take(pageSize)
            .Select(a => new AuditLogEntryDto(
                a.Id, a.OccurredAt, a.ActorType, a.ActorId, a.Action,
                a.EntityType, a.EntityId, a.BranchId,
                a.DetailsJson, a.CorrelationId))
            .ToListAsync(cancellationToken);

        // PLT-044 defense-in-depth: details were redacted at write time;
        // redact again on read so a legacy/unredacted row can never leak a
        // configured sensitive field through the query API.
        var redactedItems = items
            .Select(item => item with
            {
                DetailsJson = SensitiveDataRedactor.RedactDetails(item.DetailsJson),
            })
            .ToList();

        return new AuditLogPageResult(redactedItems, totalCount, query.Page, pageSize);
    }
}
