namespace SupplyForge.Inventory.Domain;

/// <summary>
/// Backorder (pending-demand) lifecycle (INV-023, D-14 §3a).
/// Only <see cref="Pending"/> rows are eligible for allocation; the allocator
/// drains them FIFO (INV-022) and marks a row <see cref="Fulfilled"/> once its
/// <c>AllocatedQty</c> reaches <c>Qty</c>. <see cref="Cancelled"/> rows are never
/// allocated (the demand was cancelled/reduced on the Sales side).
/// </summary>
public enum BackorderStatus
{
    Pending = 1,
    Fulfilled = 2,
    Cancelled = 3,
}