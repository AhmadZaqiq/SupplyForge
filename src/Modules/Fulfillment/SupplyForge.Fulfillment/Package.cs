namespace SupplyForge.Fulfillment;

/// <summary>
/// A physical package produced by packing (FUL-020/FUL-021). Label printing
/// is P2; the package data (id, weight, dimensions, contents) is the P1A row.
/// </summary>
public class Package
{
    public Guid Id { get; set; }

    public Guid FulfillmentOrderId { get; set; }

    /// <summary>Selling branch that owns the demand (BRN-010).</summary>
    public Guid BranchId { get; set; }

    /// <summary>Human-readable package id (FUL-021), unique per fulfillment order.</summary>
    public string Code { get; set; } = string.Empty;

    public decimal? WeightKg { get; set; }

    public decimal? LengthCm { get; set; }

    public decimal? WidthCm { get; set; }

    public decimal? HeightCm { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    public List<PackageLine> Lines { get; set; } = [];
}

/// <summary>Contents of a <see cref="Package"/> (FUL-021): picked goods packed per Sales Order line.</summary>
public class PackageLine
{
    public Guid Id { get; set; }

    public Guid PackageId { get; set; }

    public Guid SalesOrderLineId { get; set; }

    public Guid ProductId { get; set; }

    public decimal Qty { get; set; }

    public Package? Package { get; set; }
}
