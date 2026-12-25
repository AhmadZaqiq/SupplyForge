using System.Text;
using SupplyForge.Fulfillment.Contracts;

namespace SupplyForge.Fulfillment.Infrastructure;

/// <summary>
/// Pure HTML renderer for packing slips (FUL-022).
/// No database access, no business logic, no external dependencies.
/// All dynamic values are HTML-encoded.
/// </summary>
public static class PackingSlipRenderer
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
        ".section { font-size: 13pt; margin: 20px 0 4px; } " +
        "table { width: 100%; border-collapse: collapse; margin-top: 8px; } " +
        "th { text-align: left; font-size: 9pt; color: #555; border-bottom: 1px solid #999; padding: 6px 4px; } " +
        "td { font-size: 9.5pt; border-bottom: 1px solid #ddd; padding: 5px 4px; } " +
        ".qty { text-align: right; } " +
        ".note { margin-top: 12px; font-size: 9pt; color: #444; } " +
        ".footer { margin-top: 24px; border-top: 1px solid #999; padding-top: 8px; font-size: 8.5pt; color: #666; } " +
        "@media print { body { -webkit-print-color-adjust: exact; print-color-adjust: exact; } }";

    /// <summary>
    /// Renders a packing slip as an HTML document string.
    /// </summary>
    public static string Render(PackingSlipDto dto)
    {
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html>");
        sb.Append("<html lang=\"en\">");
        sb.Append("<head>");
        sb.Append("<meta charset=\"utf-8\">");
        sb.Append("<title>Packing Slip ").Append(Encode(dto.DispatchNumber)).Append("</title>");
        sb.Append("<style>").Append(Css).Append("</style>");
        sb.Append("</head>");
        sb.Append("<body>");

        // Header
        sb.Append("<div class=\"header\">");
        sb.Append("<h1 class=\"title\">Packing Slip</h1>");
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

        // Dispatched lines
        sb.Append("<h2 class=\"section\">Dispatched items</h2>");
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
        sb.Append(MetaRow("Total dispatched quantity", dto.Lines.Sum(l => l.Qty).ToString("0.####")));
        sb.Append(MetaRow("Packages on file", dto.Packages.Count.ToString()));
        sb.Append("</div>");

        // Packages on file (FUL-021 data; these are packing records, not a second dispatch quantity)
        sb.Append("<h2 class=\"section\">Packages on file</h2>");
        sb.Append("<table>");
        sb.Append("<thead><tr>");
        sb.Append("<th>Package</th>");
        sb.Append("<th>Weight (kg)</th>");
        sb.Append("<th>Dimensions (cm)</th>");
        sb.Append("<th>Contents</th>");
        sb.Append("</tr></thead>");
        sb.Append("<tbody>");
        if (dto.Packages.Count == 0)
        {
            sb.Append("<tr><td colspan=\"4\">No packages recorded.</td></tr>");
        }
        else
        {
            foreach (var package in dto.Packages)
            {
                sb.Append("<tr>");
                sb.Append("<td>").Append(Encode(package.Code)).Append("</td>");
                sb.Append("<td>").Append(Encode(FormatWeight(package.WeightKg))).Append("</td>");
                sb.Append("<td>").Append(Encode(FormatDimensions(package.LengthCm, package.WidthCm, package.HeightCm))).Append("</td>");
                sb.Append("<td>").Append(Encode(FormatContents(package.Lines))).Append("</td>");
                sb.Append("</tr>");
            }
        }
        sb.Append("</tbody>");
        sb.Append("</table>");

        sb.Append("<p class=\"note\">Dispatch quantities are the quantities shipped on this dispatch. Package quantities are packing records for the fulfillment order.</p>");

        // Footer
        sb.Append("<div class=\"footer\">");
        sb.Append("Generated on ").Append(DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm")).Append(" UTC. ");
        sb.Append("This packing slip is a packing record only and contains no financial or invoice information.");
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

    private static string FormatWeight(decimal? weightKg) =>
        weightKg is null ? "\u2014" : weightKg.Value.ToString("0.###") + " kg";

    private static string FormatDimensions(decimal? lengthCm, decimal? widthCm, decimal? heightCm) =>
        lengthCm is null || widthCm is null || heightCm is null
            ? "\u2014"
            : $"{lengthCm.Value.ToString("0.##")} x {widthCm.Value.ToString("0.##")} x {heightCm.Value.ToString("0.##")}";

    private static string FormatContents(IReadOnlyList<PackingSlipPackageLineDto> lines) =>
        lines.Count == 0
            ? "\u2014"
            : string.Join("; ", lines.Select(line =>
                $"{Encode(line.ProductName ?? line.ProductCode ?? line.ProductId.ToString("N")[..8].ToUpperInvariant())} x {line.Qty.ToString("0.####")}"));

    private static string Encode(string value) =>
        value
            .Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;")
            .Replace("\"", "&quot;")
            .Replace("'", "&#39;");
}