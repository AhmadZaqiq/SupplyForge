using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Inbound.Contracts.Receipt;
using SupplyForge.Procurement.Contracts.Receipt;

namespace SupplyForge.Finance.Infrastructure.Services;

/// <summary>
/// FIN-003 (P1B): Three-way matching service. Compares each supplier invoice
/// line against the PO line price and accepted received qty within tolerance,
/// setting per-line match status and the overall invoice status.
/// Cross-module reads use public query contracts only (MOD-1, MOD-5);
/// Finance never reads Procurement or Inbound tables directly.
/// Branch scope enforced by FinanceDbContext global query filter (BRN-010).
/// Runs in one ambient transaction (MOD-TXN-01).
/// </summary>
public sealed class ThreeWayMatchService
{
    private readonly FinanceDbContext _db;
    private readonly IPurchaseOrderLineQuery _poLineQuery;
    private readonly IAcceptedQtyQuery _acceptedQtyQuery;

    public ThreeWayMatchService(
        FinanceDbContext db,
        IPurchaseOrderLineQuery poLineQuery,
        IAcceptedQtyQuery acceptedQtyQuery)
    {
        _db = db;
        _poLineQuery = poLineQuery;
        _acceptedQtyQuery = acceptedQtyQuery;
    }

    /// <summary>
    /// Performs three-way matching on all lines of the given invoice.
    /// Sets per-line <see cref="SupplierInvoiceLine.MatchStatus"/>,
    /// <see cref="SupplierInvoiceLine.IsPriceMatch"/>,
    /// <see cref="SupplierInvoiceLine.IsQtyMatch"/>, and the overall
    /// invoice <see cref="SupplierInvoice.Status"/> to Matched or Mismatch.
    /// Invoices without a PO link remain Draft (no match possible).
    /// </summary>
    public async Task<ThreeWayMatchResult> MatchInvoiceAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        var invoice = await _db.SupplierInvoices
            .Include(i => i.Lines)
            .FirstOrDefaultAsync(i => i.Id == invoiceId, cancellationToken);

        if (invoice == null)
        {
            throw new InvalidOperationException($"Supplier invoice {invoiceId} not found.");
        }

        var lineDetails = new List<LineMatchDetail>();
        int matchedCount = 0;
        int mismatchCount = 0;

        foreach (var line in invoice.Lines)
        {
            LineMatchDetail detail = await MatchLineAsync(line, invoice.PoId, cancellationToken);
            lineDetails.Add(detail);

            if (detail.MatchStatus == InvoiceLineMatchStatus.Matched)
                matchedCount++;
            else if (detail.MatchStatus == InvoiceLineMatchStatus.Mismatch)
                mismatchCount++;
        }

        // Overall invoice status (FIN-004):
        // Matched if all lines matched, Mismatch if any mismatched,
        // Draft if no PO link or no lines.
        if (invoice.Lines.Count == 0 || invoice.PoId is null)
        {
            invoice.Status = SupplierInvoiceStatus.Draft;
        }
        else if (mismatchCount > 0)
        {
            invoice.Status = SupplierInvoiceStatus.Mismatch;
        }
        else
        {
            invoice.Status = SupplierInvoiceStatus.Matched;
        }

        invoice.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);

        return new ThreeWayMatchResult(
            invoice.Id,
            invoice.Status == SupplierInvoiceStatus.Matched ? InvoiceLineMatchStatus.Matched
                : invoice.Status == SupplierInvoiceStatus.Mismatch ? InvoiceLineMatchStatus.Mismatch
                : InvoiceLineMatchStatus.Unmatched,
            invoice.Lines.Count,
            matchedCount,
            mismatchCount,
            lineDetails);
    }

    private async Task<LineMatchDetail> MatchLineAsync(
        SupplierInvoiceLine line,
        Guid? poId,
        CancellationToken cancellationToken)
    {
        if (poId is null)
        {
            return new LineMatchDetail(
                line.Id, line.ProductId, line.Qty, line.UnitPrice,
                null, null, null, false, false,
                InvoiceLineMatchStatus.Unmatched,
                "No purchase order linked to invoice");
        }

        // Query PO line price + tolerance from Procurement (MOD-1)
        PoLineDto? poLine = await _poLineQuery.GetPoLineAsync(
            poId.Value, line.ProductId, cancellationToken);

        if (poLine is null)
        {
            return new LineMatchDetail(
                line.Id, line.ProductId, line.Qty, line.UnitPrice,
                null, null, null, false, false,
                InvoiceLineMatchStatus.Mismatch,
                $"No PO line found for PO {poId} product {line.ProductId}");
        }

        // Query accepted received qty from Inbound (MOD-1)
        decimal acceptedQty = await _acceptedQtyQuery.GetAcceptedQtyAsync(
            poId.Value, line.ProductId, cancellationToken);

        // Price match: invoice unit price within tolerance of PO price
        decimal priceToleranceAmount = poLine.Price * poLine.TolerancePercent / 100m;
        bool priceMatch = Math.Abs(line.UnitPrice - poLine.Price) <= priceToleranceAmount;

        // Qty match: invoice qty within tolerance of accepted received qty
        decimal qtyToleranceAmount = acceptedQty * poLine.TolerancePercent / 100m;
        bool qtyMatch = Math.Abs(line.Qty - acceptedQty) <= qtyToleranceAmount;

        var matchStatus = priceMatch && qtyMatch
            ? InvoiceLineMatchStatus.Matched
            : InvoiceLineMatchStatus.Mismatch;

        var reasons = new List<string>();
        if (!priceMatch)
            reasons.Add($"Price {line.UnitPrice:C} differs from PO price {poLine.Price:C} " +
                        $"(tolerance {poLine.TolerancePercent}%)");
        if (!qtyMatch)
            reasons.Add($"Qty {line.Qty} differs from accepted qty {acceptedQty} " +
                        $"(tolerance {poLine.TolerancePercent}%)");

        // Update the tracked entity
        line.MatchStatus = matchStatus;
        line.MatchReason = reasons.Count > 0 ? string.Join("; ", reasons) : null;
        line.IsPriceMatch = priceMatch;
        line.IsQtyMatch = qtyMatch;

        return new LineMatchDetail(
            line.Id, line.ProductId, line.Qty, line.UnitPrice,
            poLine.Price, poLine.TolerancePercent, acceptedQty,
            priceMatch, qtyMatch,
            matchStatus, line.MatchReason);
    }
}

/// <summary>
/// Result of a three-way match operation.
/// </summary>
public sealed record ThreeWayMatchResult(
    Guid InvoiceId,
    InvoiceLineMatchStatus OverallStatus,
    int LineCount,
    int MatchedLineCount,
    int MismatchedLineCount,
    IReadOnlyList<LineMatchDetail> LineDetails);

/// <summary>
/// Per-line match detail.
/// </summary>
public sealed record LineMatchDetail(
    Guid LineId,
    Guid ProductId,
    decimal InvoiceQty,
    decimal InvoiceUnitPrice,
    decimal? PoPrice,
    decimal? TolerancePercent,
    decimal? AcceptedQty,
    bool IsPriceMatch,
    bool IsQtyMatch,
    InvoiceLineMatchStatus MatchStatus,
    string? MatchReason);
