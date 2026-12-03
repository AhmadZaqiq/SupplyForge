using Microsoft.EntityFrameworkCore;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Procurement.Contracts.Comparison;
using SupplyForge.Procurement.Infrastructure.Data;

namespace SupplyForge.Procurement.Infrastructure;

/// <summary>
/// Read-only query service for side-by-side quote comparison (PRC-030).
/// Returns all quotes against an RFQ in a comparable format. No data
/// modification — pure query within Procurement (MOD-1).
/// <para>
/// Branch-scope enforced: the caller must have access to the RFQ's branch
/// (BRN-010). Read-only: no idempotency, no outbox, no audit writes.
/// </para>
/// </summary>
public sealed class QuoteComparisonService : IQuoteComparisonQuery
{
    private readonly ProcurementDbContext _db;
    private readonly IBranchGuard _branchGuard;

    public QuoteComparisonService(
        ProcurementDbContext db,
        IBranchGuard branchGuard)
    {
        _db = db;
        _branchGuard = branchGuard;
    }

    /// <summary>
    /// Returns all quotes against an RFQ in side-by-side comparable format,
    /// ordered by price ascending (PRC-030).
    /// </summary>
    public async Task<IReadOnlyList<QuoteComparisonDto>> CompareQuotesAsync(
        Guid rfqId,
        CancellationToken ct = default)
    {
        Rfq? rfq = await _db.Rfqs
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(r => r.Id == rfqId, ct);
        if (rfq is null)
        {
            throw new InvalidOperationException("RFQ not found (PRC-030).");
        }

        _branchGuard.RequireAccess(rfq.BranchId);

        return await _db.Quotes
            .Where(q => q.RfqId == rfqId)
            .OrderBy(q => q.Price)
            .Select(q => new QuoteComparisonDto(
                q.Id,
                q.SupplierId,
                q.Price,
                q.Qty,
                q.LeadTimeDays,
                q.ValidUntil,
                q.Terms,
                q.Status,
                q.Status == QuoteStatus.Accepted))
            .ToListAsync(ct);
    }
}
