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
    /// Consumes picked-reserved quantity on dispatch (INV-026): reduces both
    /// Staging on-hand and the reservation in the same transaction.
    /// Idempotent by <paramref name="idempotencyKey"/>.
    /// </summary>
    Task ConsumeAsync(
        Guid salesOrderId,
        string idempotencyKey,
        CancellationToken cancellationToken = default);
}