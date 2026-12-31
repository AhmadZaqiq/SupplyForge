namespace SupplyForge.Procurement;

/// <summary>
/// Purchase Requisition aggregate root (PRC-001, PRC-002). A branch-owned
/// document that lists the products a branch needs, with a quantity, unit and
/// needed-by date per line. The document number is allocated on Submit, not on
/// Create (PLT-073a); a Draft has no number yet.
/// <para>
/// Cross-module references (BranchId, DestinationWarehouseId, line ProductId)
/// are plain Guids with no cross-schema FK (DM-4).
/// </para>
/// </summary>
public class PurchaseRequisition
{
    public Guid Id { get; set; }

    /// <summary>Document number, allocated on Submit (PLT-073a). Null while Draft.</summary>
    public string? RequisitionNumber { get; set; }

    /// <summary>Branch that owns this requisition (derived from DestinationWarehouseId, DM-1).</summary>
    public Guid BranchId { get; set; }

    /// <summary>Status string code (DM-5, PRC-002).</summary>
    public string Status { get; set; } = RequisitionStatus.Draft;

    public string Justification { get; set; } = string.Empty;

    /// <summary>Destination warehouse the requisition is for (no cross-schema FK, DM-4).</summary>
    public Guid DestinationWarehouseId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    /// <summary>User who created the requisition (PLT-032 no-self-approval). Nullable for system-scope creations.</summary>
    public Guid? CreatedByUserId { get; set; }

    /// <summary>User who last approved, rejected, or returned the requisition (PLT-032 no-self-approval).</summary>
    public Guid? ApprovedByUserId { get; set; }

    public ICollection<RequisitionLine> Lines { get; set; } = new List<RequisitionLine>();
}