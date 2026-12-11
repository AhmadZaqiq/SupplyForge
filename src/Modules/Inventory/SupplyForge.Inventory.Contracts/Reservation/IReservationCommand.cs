using SupplyForge.Inventory.Contracts.Reservation;

namespace SupplyForge.Inventory.Contracts.Reservation;

/// <summary>
/// Reservation command contract (MOD-2, INV-020…026, D-14). Other modules (Sales,
/// Fulfillment) reserve, release and consume stock through this contract instead of
/// referencing the Inventory implementation.
/// </summary>
public interface IReservationCommand
{
    /// <summary>
    /// True when reservation operations are enabled (D-14 flag ON); false for
    /// the disabled stub registered while
    /// <c>Inventory:Reservation:Enabled</c> is OFF. Callers that must fail
    /// closed when reservation is unavailable (e.g. Sales confirmation,
    /// SAL-041) check this instead of catching the stub's exception.
    /// </summary>
    bool IsEnabled { get; }

    /// <summary>
    /// Reserves stock for a confirmed Sales Order (INV-020…023). FIFO by
    /// <see cref="ReserveCommand.Priority"/>; partial reservation backorders the
    /// remainder (INV-023). Idempotent by <paramref name="idempotencyKey"/>.
    /// </summary>
    Task<ReservationResultDto> ReserveAsync(
        ReserveCommand command,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases a reservation (INV-025) — on cancel or quantity reduction. The
    /// released capacity is re-allocated to the oldest pending demand (§3a).
    /// Idempotent by <paramref name="idempotencyKey"/>.
    /// </summary>
    Task ReleaseAsync(
        Guid salesOrderId,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases the reservations (and pending backorder) of ONE Sales Order
    /// line (INV-025, SAL-042 cancel-line): the line's Reserved cache share is
    /// freed and re-allocated to the oldest pending demand (§3a) in the same
    /// transaction. Other lines of the order keep their reservations.
    /// Idempotent by <paramref name="idempotencyKey"/>.
    /// </summary>
    Task ReleaseLineAsync(
        Guid salesOrderId,
        Guid salesOrderLineId,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Consumes picked-reserved quantities for a Sales Order at dispatch
    /// (INV-026): issues each picked quantity from its Staging location and
    /// reduces picked-reserved in the same transaction. Unpicked remainders
    /// stay reserved. Idempotent by <paramref name="idempotencyKey"/>.
    /// </summary>
    Task ConsumeAsync(
        Guid salesOrderId,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Confirms picking for one Sales Order line (INV-024/FUL-010…014): moves
    /// <see cref="PickReservationCommand.QtyToPick"/> Storage→Staging and
    /// transfers unpicked-reserved to picked-reserved in one transaction;
    /// <see cref="PickReservationCommand.QtyToBackorder"/> is released to a
    /// pending backorder keeping the reservation Priority (FUL-013).
    /// Idempotent by <paramref name="idempotencyKey"/>.
    /// </summary>
    Task<PickReservationResultDto> PickAsync(
        PickReservationCommand command,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns picked goods Staging→Storage (FUL-040): picked-reserved moves
    /// back to unpicked-reserved in one transaction. Idempotent by key.
    /// </summary>
    Task ReturnPickedAsync(
        Guid salesOrderId,
        Guid salesOrderLineId,
        decimal qty,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Consumes one line's picked quantity at dispatch (INV-026/FUL-031/033):
    /// issues from Staging against the reservation; partial quantities allowed.
    /// Idempotent by <paramref name="idempotencyKey"/>.
    /// </summary>
    Task ConsumePickedAsync(
        Guid salesOrderId,
        Guid salesOrderLineId,
        decimal qty,
        Guid dispatchId,
        string idempotencyKey,
        CancellationToken cancellationToken = default);
}