namespace SupplyForge.Inventory.Contracts.Reservation;

/// <summary>
/// One line of a reserve request (INV-020). <paramref name="LocationId"/> is
/// optional: when null, Inventory selects the storage location with the most
/// available quantity (deterministic tie-break by location id).
/// </summary>
public sealed record ReservationLineInput(
    Guid SalesOrderLineId,
    Guid ProductId,
    Guid WarehouseId,
    Guid? LocationId,
    decimal Qty);

/// <summary>
/// Pick confirmation for one Sales Order line (INV-024). Quantities are
/// validated against the reservation's unpicked outstanding quantity.
/// </summary>
public sealed record PickReservationCommand(
    Guid SalesOrderId,
    Guid SalesOrderLineId,
    Guid StagingLocationId,
    decimal QtyToPick,
    decimal QtyToBackorder);

/// <summary>Outcome of a pick confirmation (INV-024/FUL-013).</summary>
public sealed record PickReservationResultDto(
    decimal QtyPicked,
    decimal QtyBackordered,
    string Status);

/// <summary>
/// Command to reserve stock for a confirmed Sales Order line (INV-020…023, D-14).
/// </summary>
public sealed record ReserveCommand(
    Guid SalesOrderId,
    Guid SellingBranchId,
    DateTimeOffset Priority,
    IReadOnlyList<ReservationLineInput> Lines);

/// <summary>
/// The outcome of a reservation request (INV-023): the reserved quantity and the
/// backordered remainder per line.
/// </summary>
public sealed record ReservationResultDto(
    Guid SalesOrderId,
    IReadOnlyList<ReservationLineResultDto> Lines);

/// <summary>
/// Per-line reservation outcome: how much was reserved and how much was backordered.
/// </summary>
public sealed record ReservationLineResultDto(
    Guid SalesOrderLineId,
    Guid ProductId,
    Guid WarehouseId,
    Guid LocationId,
    decimal ReservedQty,
    decimal BackorderedQty);