namespace SupplyForge.Finance.Contracts.CustomerCreditNote;

/// <summary>
/// FIN-025 (P1B): read contract over Finance's own CustomerCreditNote table.
/// Branch scope via the DbContext global query filter (BRN-010); a
/// foreign-branch note is indistinguishable from a missing one (BRN-012).
/// </summary>
public interface ICustomerCreditNoteQuery
{
    /// <summary>Lists credit notes matching the optional filters, note date first.</summary>
    Task<IReadOnlyList<CustomerCreditNoteDto>> ListAsync(
        Guid? customerInvoiceId = null,
        Guid? customerId = null,
        string? status = null,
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
