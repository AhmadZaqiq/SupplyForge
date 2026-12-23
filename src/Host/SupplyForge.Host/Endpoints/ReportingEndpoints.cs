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
        app.MapGet(ApiRoutes.Reporting.PurchaseOrderComparison, async (
            [FromQuery] Guid? branchId,
            [FromQuery] Guid? productId,
            ReportingDbContext db,
            ICurrentBranchScope branchScope,
            IBranchGuard branchGuard,
            CancellationToken ct = default) =>
        {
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

            var rows = await query
                .OrderBy(x => x.PurchaseOrderId)
                .ThenBy(x => x.ProductId)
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

            return Results.Ok(rows);
        })
        .RequireAuthorization(SupplyForgeAuthorization.AuditReadPolicy);

        return app;
    }
}
