using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Contracts.Credit;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.MasterData.Contracts.Customer;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;

namespace SupplyForge.Finance.Infrastructure.Services;

/// <summary>
/// MOD-11…15 (P1A): authoritative credit exposure and atomic reservation.
/// <para>
/// Implements <see cref="ICreditExposureQuery"/> (MOD-11, read-only UI hint),
/// <see cref="IReserveCredit"/> (MOD-12, atomic check-and-set) and
/// <see cref="IReleaseCredit"/> (MOD-14, atomic release). Open-order exposure
/// changes <b>only</b> through reserve/release; the guarded update is a single
/// SQL transaction with a concurrency token on <see cref="CustomerCreditExposure.Version"/>
/// (MOD-12). Idempotent by idempotency key + expected version (MOD-14). Fails
/// closed (TD-3): over-limit / overdue / blocked → typed rejection, never a
/// silent success.
/// </para>
/// <para>
/// The credit limit is read from Master Data via <see cref="ICustomerQuery"/>
/// (MOD-2/MOD-4) and cached on the exposure row so the atomic path never does a
/// cross-module read inside the guarded update. Finance owns these tables
/// (MOD-1). The override path (SAL-061 / OD-05 / ADR-019) is <b>not</b>
/// implemented here — it is a separate blocked owner decision.
/// </para>
/// </summary>
public sealed class CreditExposureService : ICreditExposureQuery, IReserveCredit, IReleaseCredit
{
    private readonly FinanceDbContext _db;
    private readonly ICustomerQuery _customerQuery;
    private readonly ICurrentUser _currentUser;
    private readonly ICorrelationIdProvider _correlationIdProvider;
    private readonly IIdempotencyStore _idempotency;
    private readonly IDbSessionFactory _sessionFactory;
    private readonly IAuditWriter _audit;

    public CreditExposureService(
        FinanceDbContext db,
        ICustomerQuery customerQuery,
        ICurrentUser currentUser,
        ICorrelationIdProvider correlationIdProvider,
        IIdempotencyStore idempotency,
        IDbSessionFactory sessionFactory,
        IAuditWriter audit)
    {
        _db = db;
        _customerQuery = customerQuery;
        _currentUser = currentUser;
        _correlationIdProvider = correlationIdProvider;
        _idempotency = idempotency;
        _sessionFactory = sessionFactory;
        _audit = audit;
    }

    /// <summary>MOD-11: read-only exposure (UI hint, non-authoritative).</summary>
    public async Task<ExposureDto> GetExposureAsync(
        Guid customerId,
        DateTimeOffset? asOf = null,
        CancellationToken cancellationToken = default)
    {
        var exposure = await _db.CustomerCreditExposures
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.CustomerId == customerId, cancellationToken);

        if (exposure is null)
        {
            // No exposure row yet → no outstanding, no reservations; limit from master.
            var customer = await _customerQuery.GetCustomerCreditAsync(customerId, cancellationToken);
            var limit = customer?.CreditLimit ?? 0m;
            var blocked = customer is null || customer.Status != "Active";
            return new ExposureDto(customerId, 0m, 0m, 0m, limit, limit, blocked, asOf ?? DateTimeOffset.UtcNow, "0");
        }

        var remaining = exposure.CreditLimit - exposure.OutstandingInvoices - exposure.OpenOrderExposure;
        return new ExposureDto(
            exposure.CustomerId,
            exposure.OutstandingInvoices,
            exposure.OverdueAmount,
            exposure.OpenOrderExposure,
            exposure.CreditLimit,
            remaining,
            exposure.IsBlocked,
            asOf ?? DateTimeOffset.UtcNow,
            exposure.Version.ToString());
    }

    /// <summary>MOD-12: atomic check-and-set reservation. Fails closed.</summary>
    public async Task<ReservationResultDto> ReserveAsync(
        Guid customerId,
        Guid salesOrderId,
        decimal amount,
        Guid correlationId,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        if (amount <= 0m)
            throw new ArgumentException("Reservation amount must be positive.", nameof(amount));
        if (salesOrderId == Guid.Empty)
            throw new ArgumentException("Sales order id is required.", nameof(salesOrderId));
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            throw new ArgumentException("Idempotency key is required.", nameof(idempotencyKey));

        await using IDbSession session = await _sessionFactory.BeginAsync(cancellationToken);

        string key = BuildKey("reserve", customerId, salesOrderId, idempotencyKey);
        string hash = ComputeHash(customerId, salesOrderId, amount);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, cancellationToken);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                {
                    var existing = await _db.CreditReservations
                        .IgnoreQueryFilters()
                        .FirstOrDefaultAsync(x => x.CustomerId == customerId && x.SalesOrderId == salesOrderId, cancellationToken);
                    if (existing is null)
                        throw new InvalidOperationException(
                            "Idempotency replay found no CreditReservation for the completed key (IDEM-03).");
                    var exp = await _db.CustomerCreditExposures
                        .IgnoreQueryFilters()
                        .FirstOrDefaultAsync(x => x.CustomerId == customerId, cancellationToken);
                    await session.CommitAsync(cancellationToken);
                    return new ReservationResultDto(true, existing.ReservedAmount, exp?.OpenOrderExposure ?? 0m, null, (exp?.Version ?? 0).ToString());
                }
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on credit reserve (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this credit reservation (IDEM-05).");
        }

        var customer = await _customerQuery.GetCustomerCreditAsync(customerId, cancellationToken);
        if (customer is null)
            throw new InvalidOperationException($"Customer {customerId} not found (MOD-11).");

        // Concurrent-first-reserve race (MOD-12): two confirms for a customer
        // with no exposure row yet can both take the create branch; the loser
        // blocks on IX_CustomerCreditExposure_CustomerId and fails 2627 only
        // after the winner commits — at which point this ambient TXN survives
        // (statement aborted, TXN alive), detaches its losing inserts and
        // retries against the now-visible row. One retry covers the race.
        CustomerCreditExposure? exposure = null;
        for (int reserveAttempt = 0; ; reserveAttempt++)
        {
            exposure = await _db.CustomerCreditExposures
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(x => x.CustomerId == customerId, cancellationToken);

            if (exposure is null)
            {
                exposure = new CustomerCreditExposure
                {
                    Id = Guid.NewGuid(),
                    CustomerId = customerId,
                    CreditLimit = customer.CreditLimit,
                    IsBlocked = customer.Status != "Active",
                    Version = 0,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    RowVersion = new byte[8],
                };
                _db.CustomerCreditExposures.Add(exposure);
            }
            else
            {
                // Refresh cached limit/status from master (MOD-11).
                exposure.CreditLimit = customer.CreditLimit;
                exposure.IsBlocked = customer.Status != "Active";
            }

            // MOD-12: atomic check-and-set. Fail closed (TD-3).
            string? rejection = null;
            if (exposure.IsBlocked)
                rejection = "Blocked";
            else
            {
                var remaining = exposure.CreditLimit - exposure.OutstandingInvoices - exposure.OpenOrderExposure;
                if (amount > remaining)
                    rejection = remaining < 0m ? "Overdue" : "OverLimit";
            }

            if (rejection is not null)
            {
                await _idempotency.CompleteAsync(key, null, cancellationToken);
                await session.CommitAsync(cancellationToken);
                return new ReservationResultDto(false, 0m, exposure.OpenOrderExposure, rejection, exposure.Version.ToString());
            }

            // Upsert the per-(customer, sales order) reservation.
            var reservation = await _db.CreditReservations
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(x => x.CustomerId == customerId && x.SalesOrderId == salesOrderId, cancellationToken);
            if (reservation is null)
            {
                reservation = new CreditReservation
                {
                    Id = Guid.NewGuid(),
                    CustomerId = customerId,
                    SalesOrderId = salesOrderId,
                    ReservedAmount = amount,
                    ReleasedAmount = 0m,
                    CorrelationId = correlationId.ToString(),
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    RowVersion = new byte[8],
                };
                _db.CreditReservations.Add(reservation);
            }
            else
            {
                reservation.ReservedAmount += amount;
                reservation.UpdatedAt = DateTimeOffset.UtcNow;
            }

            exposure.OpenOrderExposure += amount;
            exposure.Version += 1;
            exposure.UpdatedAt = DateTimeOffset.UtcNow;

            try
            {
                await _db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (reserveAttempt == 0 && IsUniqueViolation(ex))
            {
                _db.ChangeTracker.Clear();
                continue;
            }

            break;
        }

        await _audit.WriteAsync(
            actorType: "System",
            actorId: _currentUser.UserId?.ToString(),
            action: "CreditReserved",
            entityType: "CustomerCreditExposure",
            entityId: exposure.Id.ToString(),
            branchId: null,
            detailsJson: $"customerId: {customerId}; salesOrderId: {salesOrderId}; amount: {amount}",
            cancellationToken);
        await _idempotency.CompleteAsync(key, null, cancellationToken);
        await session.CommitAsync(cancellationToken);
        return new ReservationResultDto(true, amount, exposure!.OpenOrderExposure, null, exposure.Version.ToString());
    }

    private static bool IsUniqueViolation(Exception ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is Microsoft.Data.SqlClient.SqlException sql && sql.Number is 2627 or 2601)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>MOD-14: atomic release. Idempotent; never below zero.</summary>
    public async Task<ReleaseResultDto> ReleaseAsync(
        Guid customerId,
        Guid salesOrderId,
        decimal amount,
        Guid correlationId,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        if (amount <= 0m)
            throw new ArgumentException("Release amount must be positive.", nameof(amount));
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            throw new ArgumentException("Idempotency key is required.", nameof(idempotencyKey));

        await using IDbSession session = await _sessionFactory.BeginAsync(cancellationToken);

        string key = BuildKey("release", customerId, salesOrderId, idempotencyKey);
        string hash = ComputeHash(customerId, salesOrderId, amount);

        IdempotencyClaimResult claim = await _idempotency.TryClaimAsync(key, hash, cancellationToken);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                {
                    var exp = await _db.CustomerCreditExposures
                        .IgnoreQueryFilters()
                        .FirstOrDefaultAsync(x => x.CustomerId == customerId, cancellationToken);
                    await session.CommitAsync(cancellationToken);
                    return new ReleaseResultDto(true, amount, exp?.OpenOrderExposure ?? 0m, (exp?.Version ?? 0).ToString());
                }
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on credit release (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this credit release (IDEM-05).");
        }

        var exposure = await _db.CustomerCreditExposures
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.CustomerId == customerId, cancellationToken);
        if (exposure is null)
        {
            await _idempotency.CompleteAsync(key, null, cancellationToken);
            await session.CommitAsync(cancellationToken);
            return new ReleaseResultDto(true, 0m, 0m, "0");
        }

        var reservation = await _db.CreditReservations
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.CustomerId == customerId && x.SalesOrderId == salesOrderId, cancellationToken);
        if (reservation is null)
        {
            await _idempotency.CompleteAsync(key, null, cancellationToken);
            await session.CommitAsync(cancellationToken);
            return new ReleaseResultDto(true, 0m, exposure.OpenOrderExposure, exposure.Version.ToString());
        }

        // Never release more than currently reserved.
        var releaseAmount = Math.Min(amount, reservation.ReservedAmount);
        reservation.ReservedAmount -= releaseAmount;
        reservation.ReleasedAmount += releaseAmount;
        reservation.UpdatedAt = DateTimeOffset.UtcNow;

        exposure.OpenOrderExposure -= releaseAmount;
        if (exposure.OpenOrderExposure < 0m)
            exposure.OpenOrderExposure = 0m;
        exposure.Version += 1;
        exposure.UpdatedAt = DateTimeOffset.UtcNow;

        await _audit.WriteAsync(
            actorType: "System",
            actorId: _currentUser.UserId?.ToString(),
            action: "CreditReleased",
            entityType: "CustomerCreditExposure",
            entityId: exposure.Id.ToString(),
            branchId: null,
            detailsJson: $"customerId: {customerId}; salesOrderId: {salesOrderId}; amount: {releaseAmount}",
            cancellationToken);

        await _db.SaveChangesAsync(cancellationToken);
        await _idempotency.CompleteAsync(key, null, cancellationToken);
        await session.CommitAsync(cancellationToken);
        return new ReleaseResultDto(true, releaseAmount, exposure.OpenOrderExposure, exposure.Version.ToString());
    }

    private static string BuildKey(string op, Guid customerId, Guid salesOrderId, string idempotencyKey) =>
        $"credit:{op}:{customerId}:{salesOrderId}:{idempotencyKey}";

    private static string ComputeHash(Guid customerId, Guid salesOrderId, decimal amount)
    {
        string input = string.Join('|', customerId, salesOrderId, amount);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(input)));
    }
}