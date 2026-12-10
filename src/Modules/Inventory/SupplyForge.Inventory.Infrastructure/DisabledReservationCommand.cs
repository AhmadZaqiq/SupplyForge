using SupplyForge.Inventory.Contracts.Reservation;

namespace SupplyForge.Inventory.Infrastructure;

/// <summary>
/// Stub implementation of <see cref="IReservationCommand"/> used when
/// <see cref="InventoryReservationOptions.Enabled"/> is false (D-14 not approved).
/// Every operation throws <see cref="ReservationDisabledException"/> so that
/// no reservation path can be accidentally exercised while the flag is OFF.
/// </summary>
public sealed class DisabledReservationCommand : IReservationCommand
{
    public bool IsEnabled => false;

    public Task<ReservationResultDto> ReserveAsync(
        ReserveCommand command, string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        throw new ReservationDisabledException();
    }

    public Task ReleaseAsync(
        Guid salesOrderId, string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        throw new ReservationDisabledException();
    }

    public Task ReleaseLineAsync(
        Guid salesOrderId, Guid salesOrderLineId, string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        throw new ReservationDisabledException();
    }

    public Task ConsumeAsync(
        Guid salesOrderId, string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        throw new ReservationDisabledException();
    }
}
