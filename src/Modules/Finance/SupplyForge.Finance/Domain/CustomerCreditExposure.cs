namespace SupplyForge.Finance.Domain;

/// <summary>
/// MOD-11/MOD-15 (P1A): Finance's authoritative per-customer credit exposure
/// record. Open-order exposure changes <b>only</b> through
/// <see cref="Contracts.Credit.IReserveCredit"/> /
/// <see cref="Contracts.Credit.IReleaseCredit"/> (atomic check-and-set);
/// invoice/overdue components are updated by invoice/payment processing.
/// <para>
/// Owned by Finance — no other module reads or writes this table (MOD-1/MOD-4).
/// The credit limit is cached here from Master Data (via
/// <c>ICustomerQuery</c>) so the atomic reserve path never depends on a
/// cross-module read inside the guarded update. A company-wide row (one per
/// customer) — not branch-owned — because credit exposure is a company-level
/// concept (MOD-11 has no branch input).
/// </para>
/// </summary>
public class CustomerCreditExposure
{
    public Guid Id { get; set; }

    /// <summary>The customer this exposure belongs to (unique).</summary>
    public Guid CustomerId { get; set; }

    /// <summary>Sum of outstanding (issued, unpaid) customer invoices.</summary>
    public decimal OutstandingInvoices { get; set; }

    /// <summary>Overdue portion of <see cref="OutstandingInvoices"/>.</summary>
    public decimal OverdueAmount { get; set; }

    /// <summary>
    /// Authoritative open-order exposure — the sum of active credit
    /// reservations (MOD-12/14). Changes only via atomic reserve/release.
    /// </summary>
    public decimal OpenOrderExposure { get; set; }

    /// <summary>Cached credit limit from Master Data (MOD-11 output).</summary>
    public decimal CreditLimit { get; set; }

    /// <summary>True when the customer is blocked (status or policy).</summary>
    public bool IsBlocked { get; set; }

    /// <summary>
    /// Monotonic version, incremented on every atomic change (MOD-12/14
    /// expected-version guard). Displayed as a string in the contract DTO.
    /// </summary>
    public long Version { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}

/// <summary>
/// MOD-12/MOD-14 (P1A): a single credit reservation against a sales order.
/// One row per (customer, sales order); the reservation amount is the
/// authoritative open-order exposure component. Released (not deleted) on
/// cancel/reduce — <see cref="ReleasedAmount"/> records the released portion.
/// </summary>
public class CreditReservation
{
    public Guid Id { get; set; }

    public Guid CustomerId { get; set; }

    /// <summary>The sales order this reservation is for (unique per customer).</summary>
    public Guid SalesOrderId { get; set; }

    /// <summary>Amount currently reserved (open-order exposure component).</summary>
    public decimal ReservedAmount { get; set; }

    /// <summary>Cumulative amount released via <c>IReleaseCredit</c>.</summary>
    public decimal ReleasedAmount { get; set; }

    /// <summary>Correlation id of the reserving confirm.</summary>
    public string? CorrelationId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}