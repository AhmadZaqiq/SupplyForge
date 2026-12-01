namespace SupplyForge.Procurement;

/// <summary>
/// Purchase Requisition status string codes (PRC-002, DM-5).
/// A2-2 B2 implements the approval transitions: Submitted → PendingApproval → Approved/Rejected/Returned for Change.
/// Conversion (PRC-004) remains out of scope.
/// </summary>
public static class RequisitionStatus
{
    public const string Draft = "Draft";

    public const string Submitted = "Submitted";

    public const string PendingApproval = "PendingApproval";

    public const string Approved = "Approved";

    public const string Rejected = "Rejected";

    public const string ReturnedForChange = "Returned for Change";

    public const string Converted = "Converted";

    public const string Cancelled = "Cancelled";
}