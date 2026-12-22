using SupplyForge.Finance.Contracts;

namespace SupplyForge.Finance.Contracts.CustomerCreditNote;

/// <summary>
/// FIN-025 (P1B): read contract over Finance's own CustomerCreditNote table.
/// Branch scope via the DbContext global query filter (BRN-010); a
/// foreign-branch note is indistinguishable from a missing one (BRN-012).
/// </summary>
public interface ICustomerCreditNoteQuery
{
    /// <summary>
    /// Lists one page of credit notes matching the optional filters, ordered
    /// by note date then creation then Id (unique tie-breaker, ADR-006 §3),
    /// with the pre-paging total (NFR-023 / PLT-076). 1-based
    /// <paramref name="page"/>, default page size 20, max 100; out-of-bounds
    /// page/pageSize throw <see cref="ArgumentOutOfRangeException"/> (the
    /// HTTP endpoint maps that to a 400 validation ProblemDetails).
    /// </summary>
    Task<PagedResult<CustomerCreditNoteDto>> ListAsync(
        Guid? customerInvoiceId = null,
        Guid? customerId = null,
        string? status = null,
        int page = Paging.DefaultPage,
        int pageSize = Paging.DefaultPageSize,
        CancellationToken cancellationToken = default);

    /// <summary>Returns one credit note, or null when not visible.</summary>
    Task<CustomerCreditNoteDto?> GetAsync(Guid creditNoteId, CancellationToken cancellationToken = default);
}

/// <summary>View of a CustomerCreditNote row. Primitives only (leaf assembly).</summary>
public sealed record CustomerCreditNoteDto(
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
