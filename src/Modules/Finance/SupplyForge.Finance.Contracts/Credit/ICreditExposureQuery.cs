namespace SupplyForge.Finance.Contracts.Credit;

/// <summary>
/// MOD-11 (P1A): Finance publishes contract ICreditExposureQuery (query — UI hints / non-authoritative).
/// Input: customer id, optional as-of timestamp.
/// Output: OutstandingInvoices, OverdueAmount, OpenOrderExposure, CreditLimit, RemainingCredit, IsBlocked, AsOf, Version.
/// </summary>
public interface ICreditExposureQuery
{
    Task<ExposureDto> GetExposureAsync(
        Guid customerId,
        DateTimeOffset? asOf = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// MOD-12 (P1A): Finance publishes atomic reservation contract IReserveCredit.
/// Atomic check-and-set against the authoritative customer credit exposure record.
/// </summary>
public interface IReserveCredit
{
    Task<ReservationResultDto> ReserveAsync(
        Guid customerId,
        Guid salesOrderId,
        decimal amount,
        Guid correlationId,
        string idempotencyKey,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// MOD-14 (P1A): Finance publishes atomic release contract IReleaseCredit.
/// Cancellation or reduction of a confirmed SO releases the corresponding credit reservation atomically.
/// </summary>
public interface IReleaseCredit
{
    Task<ReleaseResultDto> ReleaseAsync(
        Guid customerId,
        Guid salesOrderId,
        decimal amount,
        Guid correlationId,
        string idempotencyKey,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Output of ICreditExposureQuery.GetExposureAsync.
/// </summary>
public sealed record ExposureDto(
    Guid CustomerId,
    decimal OutstandingInvoices,
    decimal OverdueAmount,
    decimal OpenOrderExposure,
    decimal CreditLimit,
    decimal RemainingCredit,
    bool IsBlocked,
    DateTimeOffset AsOf,
    string Version);

/// <summary>
/// Output of IReserveCredit.ReserveAsync.
/// </summary>
public sealed record ReservationResultDto(
    bool Succeeded,
    decimal ReservedAmount,
    decimal NewExposure,
    string? RejectionReason,
    string Version);

/// <summary>
/// Output of IReleaseCredit.ReleaseAsync.
/// </summary>
public sealed record ReleaseResultDto(
    bool Succeeded,
    decimal ReleasedAmount,
    decimal NewExposure,
    string Version);
