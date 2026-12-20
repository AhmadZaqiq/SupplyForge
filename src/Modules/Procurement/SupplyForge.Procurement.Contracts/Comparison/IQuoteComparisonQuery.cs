namespace SupplyForge.Procurement.Contracts.Comparison;

/// <summary>
/// Query contract for side-by-side quote comparison (PRC-030). Returns all
/// quotes against an RFQ in a comparable format: supplier, price, qty, lead
/// time, validity, terms, status. Read-only within Procurement — no
/// cross-module reads or writes (MOD-1).
/// <para>
/// Branch-scope enforced: the caller must have access to the RFQ's branch
/// (BRN-010). Implemented by <see cref="SupplyForge.Procurement.Infrastructure.Services.QuoteComparisonService"/>.
/// </para>
/// </summary>
public interface IQuoteComparisonQuery
{
    /// <summary>
    /// Returns all quotes against an RFQ in side-by-side comparable format.
    /// </summary>
    /// <param name="rfqId">The RFQ whose quotes to compare.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Read-only list of quote comparison DTOs, ordered by price ascending.</returns>
    Task<IReadOnlyList<QuoteComparisonDto>> CompareQuotesAsync(
        Guid rfqId,
        CancellationToken ct = default);
}

/// <summary>
/// Side-by-side comparison DTO for a single quote against an RFQ (PRC-030).
/// </summary>
/// <param name="QuoteId">The quote identifier.</param>
/// <param name="SupplierId">The supplier being quoted (identifier only, DM-4).</param>
/// <param name="Price">Quoted unit price, scale 4 (DM-2).</param>
/// <param name="Qty">Quoted quantity, scale 4 (DM-2).</param>
/// <param name="LeadTimeDays">Quoted lead time in days.</param>
/// <param name="ValidUntil">Quote validity expiry.</param>
/// <param name="Terms">Commercial terms (free text).</param>
/// <param name="Status">Quote status string code (PRC-022, DM-5).</param>
/// <param name="IsAccepted">True when the quote has been accepted.</param>
public sealed record QuoteComparisonDto(
    Guid QuoteId,
    Guid SupplierId,
    decimal Price,
    decimal Qty,
    int LeadTimeDays,
    DateTimeOffset ValidUntil,
    string Terms,
    string Status,
    bool IsAccepted);
