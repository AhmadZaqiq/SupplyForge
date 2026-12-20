namespace SupplyForge.MasterData.Contracts.Customer;

/// <summary>
/// Query contract for reading customer master data (MOD-11, FIN-041, SAL-001).
/// Master Data owns customer data (including the credit limit and status);
/// Finance and Sales read it through this contract to avoid a compile-time
/// dependency on Master Data implementation (MOD-2/MOD-4).
/// </summary>
public interface ICustomerQuery
{
    /// <summary>
    /// Returns the customer's credit limit and status, or null if the customer
    /// does not exist.
    /// </summary>
    Task<CustomerCreditDto?> GetCustomerCreditAsync(
        Guid customerId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the customer's identity and status (SAL-001, SAL-030), or null if
    /// the customer does not exist.
    /// <para>
    /// Default implementation returns null so existing fakes that only implement
    /// <see cref="GetCustomerCreditAsync"/> keep compiling; the production
    /// provider overrides it.
    /// </para>
    /// </summary>
    Task<CustomerDto?> GetCustomerAsync(
        Guid customerId,
        CancellationToken cancellationToken = default)
    {
        _ = customerId;
        _ = cancellationToken;
        return Task.FromResult<CustomerDto?>(null);
    }
}

/// <summary>
/// Read-only customer credit data for exposure computation (MOD-11).
/// </summary>
public sealed record CustomerCreditDto(
    Guid Id,
    decimal CreditLimit,
    string Status);

/// <summary>
/// Read-only customer identity/status for Sales order entry (SAL-001).
/// </summary>
public sealed record CustomerDto(
    Guid Id,
    string Code,
    string Name,
    string Status)
{
    /// <summary>
    /// FIN-021 (FIN-020 D5): payment-term due days for invoice due-date
    /// derivation; null when the customer has no payment term assigned.
    /// </summary>
    public int? DueDays { get; init; }
}