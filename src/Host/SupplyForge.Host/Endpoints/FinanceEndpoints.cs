using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SupplyForge.Finance.Contracts.CustomerInvoice;
using SupplyForge.Host.Api;
using SupplyForge.Host.Authorization;

namespace SupplyForge.Host.Endpoints;

/// <summary>
/// FIN-HTTP (B-12 Option B, 2026-12-15): Finance AR HTTP surface — thin
/// mapping over Finance services; no business logic here (MOD rules,
/// BRN-011…014 live in the services / DbContext filters).
///
/// Agent defaults (owner review):
/// - Permissions: Company Administrator only (FinanceArSeed); reads →
///   finance.customerinvoice.read / finance.customercreditnote.read.
/// - Every POST requires an <c>Idempotency-Key</c> header; missing → 400.
/// - Foreign-branch access: single reads → 404 (BRN-012, query-filter
///   invisibility); service branch denials → 403 (BRN-013);
///   <see cref="ArgumentException"/> → 400; rule violations
///   (<see cref="InvalidOperationException"/>) → 409.
/// </summary>
public static class FinanceEndpoints
{
    private const string IdempotencyKeyHeader = "Idempotency-Key";

    public static IEndpointRouteBuilder MapFinanceEndpoints(this IEndpointRouteBuilder app)
    {
        // FIN-020/022: invoice list (branch scope via query filter, BRN-010).
        app.MapGet(ApiRoutes.Finance.CustomerInvoices, async (
            [FromQuery] Guid? customerId,
            [FromQuery] string? status,
            [FromQuery] Guid? branchId,
            ICustomerInvoiceQuery query,
            CancellationToken ct) =>
        {
            var rows = await query.ListAsync(customerId, status, branchId, ct);
            return Results.Ok(rows);
        })
        .RequireAuthorization(SupplyForgeAuthorization.FinanceCustomerInvoiceReadPolicy)
        .WithName("ListCustomerInvoices")
        .WithSummary("FIN-020/022: list customer invoices (branch-scoped)");

        // FIN-020/022: invoice detail; foreign/missing → 404 (BRN-012).
        app.MapGet(ApiRoutes.Finance.CustomerInvoice, async (
            Guid id,
            ICustomerInvoiceQuery query,
            CancellationToken ct) =>
        {
            var detail = await query.GetAsync(id, ct);
            return detail is null ? NotFound() : Results.Ok(detail);
        })
        .RequireAuthorization(SupplyForgeAuthorization.FinanceCustomerInvoiceReadPolicy)
        .WithName("GetCustomerInvoice")
        .WithSummary("FIN-020/022: read one customer invoice");

        return app;
    }

    private static IResult MissingIdempotencyKey() =>
        ValidationFailed("An Idempotency-Key header is required for finance commands.");

    private static IResult ValidationFailed(string detail) => Results.Problem(
        statusCode: StatusCodes.Status400BadRequest,
        title: "validation_failed",
        detail: detail,
        extensions: new Dictionary<string, object?> { ["code"] = "validation_failed" });

    private static IResult NotFound() => Results.Problem(
        statusCode: StatusCodes.Status404NotFound,
        title: "not_found",
        extensions: new Dictionary<string, object?> { ["code"] = "not_found" });

    private static IResult Forbidden() => Results.Problem(
        statusCode: StatusCodes.Status403Forbidden,
        title: "forbidden",
        extensions: new Dictionary<string, object?> { ["code"] = "forbidden" });

    private static IResult Conflict(string detail) => Results.Problem(
        statusCode: StatusCodes.Status409Conflict,
        title: "conflict",
        detail: detail,
        extensions: new Dictionary<string, object?> { ["code"] = "conflict" });

    private static bool TryGetIdempotencyKey(HttpContext http, out string key)
    {
        key = http.Request.Headers[IdempotencyKeyHeader].FirstOrDefault() ?? string.Empty;
        return !string.IsNullOrWhiteSpace(key);
    }
}
