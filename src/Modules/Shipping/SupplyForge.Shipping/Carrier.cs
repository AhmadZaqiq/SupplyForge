namespace SupplyForge.Shipping.Domain;

/// <summary>
/// SHP-001: a carrier master record (company-wide, not branch-owned). Captures
/// the carrier's name, code, service levels, contact, tracking URL pattern and
/// active flag. <see cref="IntegrationType"/> is Manual in P1; automated
/// adapters (and their encrypted credentials, "when present") are P2, so P1
/// carriers never carry credentials.
/// </summary>
public class Carrier
{
    public Guid Id { get; set; }

    /// <summary>Carrier display name (required).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Short unique carrier code (required, unique per company).</summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>Optional comma-separated service levels (e.g. "Standard,Express").</summary>
    public string? ServiceLevels { get; set; }

    public string? ContactName { get; set; }

    public string? ContactPhone { get; set; }

    public string? ContactEmail { get; set; }

    /// <summary>
    /// Optional tracking URL pattern containing a <c>{tracking}</c> placeholder
    /// (e.g. <c>https://carrier.example/track?={tracking}</c>).
    /// </summary>
    public string? TrackingUrlPattern { get; set; }

    /// <summary>Inactive carriers are hidden from new shipments but never deleted.</summary>
    public bool IsActive { get; set; } = true;

    public CarrierIntegrationType IntegrationType { get; set; } = CarrierIntegrationType.Manual;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Optimistic-concurrency token (DM-3 / ADR-006).</summary>
    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}