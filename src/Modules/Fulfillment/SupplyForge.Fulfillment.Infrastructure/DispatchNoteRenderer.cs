using System.Text;
using SupplyForge.Fulfillment.Contracts;

namespace SupplyForge.Fulfillment.Infrastructure;

/// <summary>
/// Pure HTML renderer for dispatch notes (FUL-034).
/// No database access, no business logic, no external dependencies.
/// All dynamic values are HTML-encoded.
/// </summary>
public static class DispatchNoteRenderer
{
    private const string Css =
        "@page { size: A4; margin: 2cm; } " +
        "body { font-family: system-ui, -apple-system, Segoe UI, Roboto, sans-serif; font-size: 11pt; color: #111; } " +
        ".header { border-bottom: 2px solid #111; padding-bottom: 8px; margin-bottom: 20px; } " +
        ".title { font-size: 18pt; font-weight: bold; margin: 0; } " +
        ".subtitle { font-size: 10pt; color: #555; margin: 2px 0 0 0; } " +
        ".meta-grid { display: grid; grid-template-columns: 1fr 1fr; gap: 4px 16px; margin-bottom: 16px; font-size: 10pt; } " +
        ".meta-row { display: contents; } " +
        ".meta-label { font-weight: bold; color: #333; } " +
        ".meta-value { color: #111; } " +
        "table { width: 100%; border-collapse: collapse; margin-top: 8px; } " +
        "th { text-align: left; font-size: 9pt; color: #555; border-bottom: 1px solid #999; padding: 6px 4px; } " +
        "td { font-size: 9.5pt; border-bottom: 1px solid #ddd; padding: 5px 4px; } " +
        ".qty { text-align: right; } " +
        ".footer { margin-top: 24px; border-top: 1px solid #999; padding-top: 8px; font-size: 8.5pt; color: #666; } " +
        "@media print { body { -webkit-print-color-adjust: exact; print-color-adjust: exact; } }";

    /// <summary>
    /// Renders a dispatch note as an HTML document string.
    /// </summary>
    public static string Render(DispatchNoteDto dto)
    {
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html>");
        sb.Append("<html lang=\"en\">");
        sb.Append("<head>");
        sb.Append("<meta charset=\"utf-8\">");
        sb.Append("<title>Dispatch Note ").Append(Encode(dto.DispatchNumber)).Append("</title>");
        sb.Append("<style>").Append(Css).Append("</style>");
        sb.Append("</head>");
        sb.Append("<body>");

        // Header
        sb.Append("<div class=\"header\">");
        sb.Append("<h1 class=\"title\">Dispatch Note</h1>");
        sb.Append("<p class=\"subtitle\">SupplyForge &mdash; Goods Dispatch</p>");
        sb.Append("</div>");

        // Meta grid
        sb.Append("<div class=\"meta-grid\">");
        sb.Append(MetaRow("Dispatch number", dto.DispatchNumber));
        sb.Append(MetaRow("Dispatch date", dto.DispatchedAt.ToString("yyyy-MM-dd HH:mm")));
        sb.Append(MetaRow("Status", dto.Status));
        sb.Append(MetaRow("Sales order", dto.SalesOrderNumber ?? dto.SalesOrderId.ToString("N")[..8].ToUpperInvariant()));
        sb.Append(MetaRow("Customer", dto.CustomerName ?? dto.CustomerCode ?? dto.CustomerId?.ToString("N")[..8].ToUpperInvariant() ?? "\u2014"));
        sb.Append(MetaRow("Warehouse", dto.WarehouseName ?? dto.WarehouseCode ?? "\u2014"));
        sb.Append(MetaRow("Carrier", dto.CarrierName ?? dto.CarrierCode ?? "\u2014"));
        sb.Append(MetaRow("Tracking", dto.TrackingNumber ?? "\u2014"));
        sb.Append("</div>");

        // Lines table
        sb.Append("<table>");
        sb.Append("<thead><tr>");
        sb.Append("<th>Product</th>");
        sb.Append("<th class=\"qty\">Qty</th>");
        sb.Append("<th>Sales order line</th>");
        sb.Append("</tr></thead>");
        sb.Append("<tbody>");
        foreach (var line in dto.Lines)
        {
            sb.Append("<tr>");
            sb.Append("<td>").Append(Encode(line.ProductName ?? line.ProductCode ?? line.ProductId.ToString("N")[..8].ToUpperInvariant())).Append("</td>");
            sb.Append("<td class=\"qty\">").Append(line.Qty.ToString("0.####")).Append("</td>");
            sb.Append("<td>").Append(line.SalesOrderLineId.ToString("N")[..8].ToUpperInvariant()).Append("</td>");
            sb.Append("</tr>");
        }
        sb.Append("</tbody>");
        sb.Append("</table>");

        // Totals
        sb.Append("<div class=\"meta-grid\">");
        sb.Append(MetaRow("Total lines", dto.Lines.Count.ToString()));
        sb.Append(MetaRow("Total quantity", dto.Lines.Sum(l => l.Qty).ToString("0.####")));
        sb.Append("</div>");

        // Footer
        sb.Append("<div class=\"footer\">");
        sb.Append("Generated on ").Append(DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm")).Append(" UTC. ");
        sb.Append("This document is a dispatch record only and contains no financial or invoice information.");
        sb.Append("</div>");

        sb.Append("</body>");
        sb.Append("</html>");
        return sb.ToString();
    }

    private static string MetaRow(string label, string value) =>
        "<div class=\"meta-row\">" +
        "<span class=\"meta-label\">" + Encode(label) + ":</span>" +
        "<span class=\"meta-value\">" + Encode(value) + "</span>" +
        "</div>";

    private static string Encode(string value) =>
        value
            .Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;")
            .Replace("\"", "&quot;")
            .Replace("'", "&#39;");
}
