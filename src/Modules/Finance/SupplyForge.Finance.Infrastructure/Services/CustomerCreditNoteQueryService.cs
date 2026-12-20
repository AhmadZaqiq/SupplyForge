using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Contracts.CustomerCreditNote;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;

namespace SupplyForge.Finance.Infrastructure.Services;

/// <summary>
/// FIN-025 read side: queries Finance's own CustomerCreditNote table
/// (MOD-1). Branch scope from the DbContext global query filter (BRN-010).
/// </summary>
public sealed class CustomerCreditNoteQueryService : ICustomerCreditNoteQuery
{
    private readonly FinanceDbContext _db;

    public CustomerCreditNoteQueryService(FinanceDbContext db)
    {
        _db = db;
    }

    public async Task<IReadOnlyList<CustomerCreditNoteDto>> ListAsync(
        Guid? customerInvoiceId = null,
        Guid? customerId = null,
        string? status = null,
        CancellationToken cancellationToken = default)
    {
        var query = _db.CustomerCreditNotes.AsNoTracking();

        if (customerInvoiceId is { } iid)
        {
            query = query.Where(n => n.CustomerInvoiceId == iid);
        }

        if (customerId is { } cid)
        {
            query = query.Where(n => n.CustomerId == cid);
        }

        if (!string.IsNullOrWhiteSpace(status)
            && Enum.TryParse<CustomerCreditNoteStatus>(status, ignoreCase: true, out var parsed))
        {
            query = query.Where(n => n.Status == parsed);
        }

        var rows = await query
            .OrderBy(n => n.NoteDate)
            .ThenBy(n => n.CreatedAt)
            .ToListAsync(cancellationToken);

        return rows.Select(ToDto).ToList();
    }

    public async Task<CustomerCreditNoteDto?> GetAsync(
        Guid creditNoteId,
        CancellationToken cancellationToken = default)
    {
        var note = await _db.CustomerCreditNotes
            .AsNoTracking()
            .FirstOrDefaultAsync(n => n.Id == creditNoteId, cancellationToken);

        return note is null ? null : ToDto(note);
    }

    private static CustomerCreditNoteDto ToDto(CustomerCreditNote n) => new(
        n.Id,
        n.CustomerId,
        n.NoteNumber,
        n.NoteDate,
        n.Amount,
        n.Reason,
        n.CustomerInvoiceId,
        n.BranchId,
        n.Status.ToString(),
        n.CreatedAt,
        n.UpdatedAt);
}
