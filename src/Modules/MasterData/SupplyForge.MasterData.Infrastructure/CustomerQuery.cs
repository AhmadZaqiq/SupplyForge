using Microsoft.EntityFrameworkCore;
using SupplyForge.MasterData.Contracts.Customer;
using SupplyForge.MasterData.Infrastructure.Data;

namespace SupplyForge.MasterData.Infrastructure;

/// <summary>
/// Production implementation of <see cref="ICustomerQuery"/> (MOD-11, FIN-041, SAL-001).
/// Reads the customer credit limit, status and identity from the master_data
/// schema so Finance and Sales need not reference Master Data implementation
/// (MOD-2/MOD-4). Customer is company-shared (no branch filter), so no branch
/// scope applies.
/// </summary>
public sealed class CustomerQuery : ICustomerQuery
{
    private readonly MasterDataDbContext _db;

    public CustomerQuery(MasterDataDbContext db)
    {
        _db = db;
    }

    public async Task<CustomerCreditDto?> GetCustomerCreditAsync(
        Guid customerId,
        CancellationToken cancellationToken = default)
    {
        return await _db.Customers
            .Where(c => c.Id == customerId)
            .Select(c => new CustomerCreditDto(c.Id, c.CreditLimit, c.Status))
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<CustomerDto?> GetCustomerAsync(
        Guid customerId,
        CancellationToken cancellationToken = default)
    {
        return await _db.Customers
            .Where(c => c.Id == customerId)
            .Select(c => new CustomerDto(c.Id, c.Code, c.Name, c.Status)
            {
                DueDays = c.PaymentTerm != null ? (int?)c.PaymentTerm.DueDays : null,
            })
            .FirstOrDefaultAsync(cancellationToken);
    }
}