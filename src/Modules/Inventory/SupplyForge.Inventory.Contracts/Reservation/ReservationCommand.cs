namespace SupplyForge.Inventory.Contracts.Reservation;

/// <summary>
/// A reservation request line (INV-020). Quantity must be positive; the warehouse
/// is the stock branch; location is optional (the service picks an eligible one when
/// null, matching the availability eligibility rule).
/// </summary>
public sealed record ReservationLineInput(
    Guid SalesOrderLineId,
    Guid ProductId,
    Guid WarehouseId,
    Guid? LocationId,
    decimal Qty);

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