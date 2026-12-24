using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Host.Api;
using SupplyForge.Host.Authorization;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Reporting.Contracts;
using SupplyForge.Reporting.Infrastructure.Data;

namespace SupplyForge.Host.Endpoints;

/// <summary>
/// PRC-060: reporting endpoint for PO promised-vs-actual comparison data
/// (dates, quantities, quoted vs invoiced price). Thin mapping over the
/// Reporting read model; no business logic here (MOD rules).
/// </summary>
public static class ReportingEndpoints
{
    public static IEndpointRouteBuilder MapReportingEndpoints(this IEndpointRouteBuilder app)
    {
        // PRC-060: PO promised-vs-actual comparison list (branch-scoped read).
        // NFR-023: paginated, default page=1/pageSize=20, max pageSize=100,
        // deterministic ORDER BY + Id tie-breaker, PagedResult envelope,
        // 400 validation_failed for out-of-bounds page/pageSize.
        app.MapGet(ApiRoutes.Reporting.PurchaseOrderComparison, async (
            [FromQuery] Guid? branchId,
            [FromQuery] Guid? productId,
            ReportingDbContext db,
            ICurrentBranchScope branchScope,
            IBranchGuard branchGuard,
            int page = Paging.DefaultPage,
            int pageSize = Paging.DefaultPageSize,
            CancellationToken ct = default) =>
        {
            if (!Paging.IsValid(page, pageSize))
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "validation_failed",
                    extensions: new Dictionary<string, object?> { ["code"] = "validation_failed" });
            }

            if (branchId is Guid bid && !branchGuard.TryRequireAccess(bid))
            {
                return Results.NotFound();
            }

            var query = db.PurchaseOrderComparisons.AsQueryable();

            if (branchId is Guid filtered)
            {
                query = query.Where(x => x.BranchId == filtered);
            }

            if (productId is Guid pid)
            {
                query = query.Where(x => x.ProductId == pid);
            }

            int total = await query.CountAsync(ct);

            var rows = await query
                .OrderBy(x => x.PurchaseOrderId)
                .ThenBy(x => x.ProductId)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .Select(x => new PurchaseOrderComparisonDto(
                    x.PurchaseOrderId,
                    x.ProductId,
                    x.BranchId,
                    x.OrderedQty,
                    x.ReceivedQty,
                    x.InvoicedQty,
                    x.PromisedDate,
                    x.ActualDate,
                    x.QuotedPrice,
                    x.InvoicedPrice))
                .ToListAsync(ct);

            return Results.Ok(new PagedResult<PurchaseOrderComparisonDto>(
                rows, total, page, pageSize));
        })
        .RequireAuthorization(SupplyForgeAuthorization.AuditReadPolicy);

        return app;
    }
}
