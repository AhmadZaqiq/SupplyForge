using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SupplyForge.Finance.Contracts.CustomerCreditNote;
using SupplyForge.Finance.Contracts.CustomerInvoice;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.Host.Api;
using SupplyForge.Host.Authorization;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Finance.Contracts;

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

            var result = await query.ListAsync(customerId, status, branchId, page, pageSize, ct);
            return Results.Ok(result);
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

        // FIN-030: record a customer payment. RecordingBranchId is required
        // in the body (FIN-046 branch context; company-wide callers have no
        // single branch) — the service enforces scope + permission.
        app.MapPost(ApiRoutes.Finance.RecordCustomerPayment, async (
            [FromBody] RecordCustomerPaymentRequest request,
            HttpContext http,
            CustomerPaymentService service,
            CancellationToken ct) =>
        {
            if (!TryGetIdempotencyKey(http, out var key))
            {
                return MissingIdempotencyKey();
            }

            if (request.RecordingBranchId is not { } recordingBranchId || recordingBranchId == Guid.Empty)
            {
                return ValidationFailed("recordingBranchId is required (FIN-046).");
            }

            return await Guard(async () =>
            {
                var payment = await service.RecordPaymentAsync(
                    request.CustomerId,
                    recordingBranchId,
                    request.PaymentDate ?? DateTimeOffset.UtcNow,
                    request.Method,
                    request.Reference,
                    request.Amount,
                    key,
                    ct);
                return Results.Created(
                    $"/api/v1/finance/customer-payments/{payment.Id}",
                    ToResponse(payment));
            });
        })
        .RequireAuthorization(SupplyForgeAuthorization.FinancePaymentRecordPolicy)
        .WithName("RecordCustomerPayment")
        .WithSummary("FIN-030: record a customer payment");

        // FIN-030/FIN-047: allocate across invoices (cross-branch needs
        // finance.payment.cross_branch — enforced in the service).
        app.MapPost(ApiRoutes.Finance.AllocateCustomerPayment, async (
            Guid id,
            [FromBody] AllocateCustomerPaymentRequest request,
            HttpContext http,
            CustomerPaymentService service,
            CancellationToken ct) =>
        {
            if (!TryGetIdempotencyKey(http, out var key))
            {
                return MissingIdempotencyKey();
            }

            if (request.Allocations is null || request.Allocations.Count == 0)
            {
                return ValidationFailed("At least one allocation is required.");
            }

            return await Guard(async () =>
            {
                var allocations = await service.AllocateAsync(
                    id,
                    request.Allocations.Select(a => (a.CustomerInvoiceId, a.Amount)),
                    key,
                    ct);
                return Results.Ok(allocations.Select(ToResponse).ToList());
            });
        })
        .RequireAuthorization(SupplyForgeAuthorization.FinancePaymentAllocatePolicy)
        .WithName("AllocateCustomerPayment")
        .WithSummary("FIN-030: allocate a customer payment across invoices");

        // FIN-030 (AR reversal; PRD FIN-014 is AP-side): reversedBy = caller identity.
        app.MapPost(ApiRoutes.Finance.ReverseCustomerPayment, async (
            Guid id,
            [FromBody] ReverseCustomerPaymentRequest request,
            HttpContext http,
            CustomerPaymentService service,
            CancellationToken ct) =>
        {
            if (!TryGetIdempotencyKey(http, out _))
            {
                return MissingIdempotencyKey();
            }

            var reversedBy = http.User.FindFirstValue(ClaimTypes.NameIdentifier)
                ?? http.User.Identity?.Name
                ?? "unknown";

            return await Guard(async () =>
            {
                var payment = await service.ReversePaymentAsync(id, request.Reason, reversedBy, ct);
                return Results.Ok(ToResponse(payment));
            });
        })
        .RequireAuthorization(SupplyForgeAuthorization.FinancePaymentRecordPolicy)
        .WithName("ReverseCustomerPayment")
        .WithSummary("FIN-030: reverse a customer payment");

        // FIN-025: create a credit note (Draft; branch+customer from invoice).
        app.MapPost(ApiRoutes.Finance.CreateCustomerCreditNote, async (
            [FromBody] CreateCustomerCreditNoteRequest request,
            HttpContext http,
            CustomerCreditNoteService service,
            CancellationToken ct) =>
        {
            if (!TryGetIdempotencyKey(http, out var key))
            {
                return MissingIdempotencyKey();
            }

            return await Guard(async () =>
            {
                var note = await service.CreateCreditNoteAsync(
                    request.CustomerInvoiceId,
                    request.NoteNumber,
                    request.Amount,
                    request.Reason,
                    request.NoteDate,
                    key,
                    ct);
                return Results.Created(
                    $"/api/v1/finance/customer-credit-notes/{note.Id}",
                    ToResponse(note));
            });
        })
        .RequireAuthorization(SupplyForgeAuthorization.FinanceCreditNoteCreatePolicy)
        .WithName("CreateCustomerCreditNote")
        .WithSummary("FIN-025: create a customer credit note");

        // FIN-025/FIN-CALC-13: apply (caps + exposure in the service).
        app.MapPost(ApiRoutes.Finance.ApplyCustomerCreditNote, async (
            Guid id,
            HttpContext http,
            CustomerCreditNoteService service,
            CancellationToken ct) =>
        {
            if (!TryGetIdempotencyKey(http, out var key))
            {
                return MissingIdempotencyKey();
            }

            return await Guard(async () =>
            {
                var note = await service.ApplyCreditNoteAsync(id, key, ct);
                return Results.Ok(ToResponse(note));
            });
        })
        .RequireAuthorization(SupplyForgeAuthorization.FinanceCreditNoteApplyPolicy)
        .WithName("ApplyCustomerCreditNote")
        .WithSummary("FIN-025: apply a customer credit note");

        // FIN-025: void (blocked when it would reopen a Paid invoice).
        app.MapPost(ApiRoutes.Finance.VoidCustomerCreditNote, async (
            Guid id,
            [FromBody] VoidCustomerCreditNoteRequest? request,
            HttpContext http,
            CustomerCreditNoteService service,
            CancellationToken ct) =>
        {
            if (!TryGetIdempotencyKey(http, out _))
            {
                return MissingIdempotencyKey();
            }

            return await Guard(async () =>
            {
                var note = await service.VoidCreditNoteAsync(id, request?.Reason, ct);
                return Results.Ok(ToResponse(note));
            });
        })
        .RequireAuthorization(SupplyForgeAuthorization.FinanceCreditNoteVoidPolicy)
        .WithName("VoidCustomerCreditNote")
        .WithSummary("FIN-025: void a customer credit note");

        // FIN-025: credit note list (branch scope via query filter, BRN-010).
        app.MapGet(ApiRoutes.Finance.CustomerCreditNotes, async (
            [FromQuery] Guid? customerInvoiceId,
            [FromQuery] Guid? customerId,
            [FromQuery] string? status,
            ICustomerCreditNoteQuery query,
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

            var result = await query.ListAsync(customerInvoiceId, customerId, status, page, pageSize, ct);
            return Results.Ok(result);
        })
        .RequireAuthorization(SupplyForgeAuthorization.FinanceCustomerCreditNoteReadPolicy)
        .WithName("ListCustomerCreditNotes")
        .WithSummary("FIN-025: list customer credit notes (branch-scoped)");

        // FIN-025: credit note detail; foreign/missing → 404 (BRN-012).
        app.MapGet(ApiRoutes.Finance.CustomerCreditNote, async (
            Guid id,
            ICustomerCreditNoteQuery query,
            CancellationToken ct) =>
        {
            var note = await query.GetAsync(id, ct);
            return note is null ? NotFound() : Results.Ok(note);
        })
        .RequireAuthorization(SupplyForgeAuthorization.FinanceCustomerCreditNoteReadPolicy)
        .WithName("GetCustomerCreditNote")
        .WithSummary("FIN-025: read one customer credit note");

        return app;
    }

    private static async Task<IResult> Guard(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (BranchNotFoundException)
        {
            return NotFound();
        }
        catch (BranchAccessDeniedException ex)
        {
            return Forbidden(ex.Message);
        }
        catch (ArgumentException ex)
        {
            return ValidationFailed(ex.Message);
        }
        catch (ConcurrencyConflictException ex)
        {
            return Conflict(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(ex.Message);
        }
    }

    private static CustomerPaymentResponse ToResponse(CustomerPayment payment) => new(
        payment.Id,
        payment.CustomerId,
        payment.RecordingBranchId,
        payment.PaymentDate,
        payment.Method,
        payment.Reference,
        payment.Amount,
        payment.UnallocatedAmount,
        payment.Status.ToString(),
        payment.CreatedAt);

    private static CustomerPaymentAllocationResponse ToResponse(CustomerPaymentAllocation allocation) => new(
        allocation.Id,
        allocation.PaymentId,
        allocation.CustomerInvoiceId,
        allocation.RecordingBranchId,
        allocation.InvoiceBranchId,
        allocation.Amount,
        allocation.AllocatedAt);

    private static CustomerCreditNoteResponse ToResponse(CustomerCreditNote note) => new(
        note.Id,
        note.CustomerId,
        note.NoteNumber,
        note.NoteDate,
        note.Amount,
        note.Reason,
        note.CustomerInvoiceId,
        note.BranchId,
        note.Status.ToString(),
        note.CreatedAt,
        note.UpdatedAt);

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

    private static IResult Forbidden(string? detail = null) => Results.Problem(
        statusCode: StatusCodes.Status403Forbidden,
        title: "forbidden",
        detail: detail,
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

/// <summary>FIN-030: record-payment request body.</summary>
public sealed record RecordCustomerPaymentRequest(
    Guid CustomerId,
    Guid? RecordingBranchId,
    string Method,
    string Reference,
    decimal Amount,
    DateTimeOffset? PaymentDate = null);

/// <summary>FIN-030/FIN-047: allocate request body.</summary>
public sealed record AllocateCustomerPaymentRequest(List<AllocationRequest> Allocations);

/// <summary>FIN-030: one allocation leg.</summary>
public sealed record AllocationRequest(Guid CustomerInvoiceId, decimal Amount);

/// <summary>FIN-030 (AR reversal): reverse request body.</summary>
public sealed record ReverseCustomerPaymentRequest(string Reason);

/// <summary>FIN-030: payment response DTO (never the EF entity).</summary>
public sealed record CustomerPaymentResponse(
    Guid Id,
    Guid CustomerId,
    Guid RecordingBranchId,
    DateTimeOffset PaymentDate,
    string Method,
    string Reference,
    decimal Amount,
    decimal UnallocatedAmount,
    string Status,
    DateTimeOffset CreatedAt);

/// <summary>FIN-030: allocation response DTO.</summary>
public sealed record CustomerPaymentAllocationResponse(
    Guid Id,
    Guid PaymentId,
    Guid CustomerInvoiceId,
    Guid RecordingBranchId,
    Guid InvoiceBranchId,
    decimal Amount,
    DateTimeOffset AllocatedAt);

/// <summary>FIN-025: create-credit-note request body.</summary>
public sealed record CreateCustomerCreditNoteRequest(
    Guid CustomerInvoiceId,
    string NoteNumber,
    decimal Amount,
    string Reason,
    DateTimeOffset? NoteDate = null);

/// <summary>FIN-025: void request body (optional).</summary>
public sealed record VoidCustomerCreditNoteRequest(string? Reason = null);

/// <summary>FIN-025: credit-note response DTO (never the EF entity).</summary>
public sealed record CustomerCreditNoteResponse(
    Guid Id,
    Guid CustomerId,
    string NoteNumber,
    DateTimeOffset NoteDate,
    decimal Amount,
    string Reason,
    Guid CustomerInvoiceId,
    Guid BranchId,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);
