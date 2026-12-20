using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SupplyForge.MasterData.Domain;
using SupplyForge.MasterData.Infrastructure;
using SupplyForge.MasterData.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Security;

namespace SupplyForge.MasterData.IntegrationTests;

/// <summary>
/// FIN-020 INC3 / D5: Customer.PaymentTermId → CustomerDto.DueDays for
/// invoice due-date derivation. Throwaway database per test — the shared
/// development database is never modified (NFR-051: FIN-021 in test name).
/// </summary>
public class CustomerPaymentTermDueDaysTests
{
    [Fact]
    public async Task FIN_021_CustomerQuery_DueDaysFromPaymentTerm()
    {
        var dbName = ThrowawayDatabase.NewName("fin020demo");
        await ThrowawayDatabase.CreateAsync(dbName);
        try
        {
            await using var db = new MasterDataDbContext(
                ThrowawayDatabase.MasterData(dbName), SystemBranchScope.Create());
            await db.GetService<IMigrator>().MigrateAsync();

            var term = new PaymentTerm
            {
                Id = Guid.NewGuid(),
                Code = "NET14",
                Name = "Net 14",
                DueDays = 14,
                CreatedAt = DateTimeOffset.UtcNow,
            };
            db.PaymentTerms.Add(term);

            var withTerm = new Customer
            {
                Id = Guid.NewGuid(),
                Code = "CUS-DUE14",
                Name = "Due14",
                PaymentTermId = term.Id,
                CreatedAt = DateTimeOffset.UtcNow,
            };
            var withoutTerm = new Customer
            {
                Id = Guid.NewGuid(),
                Code = "CUS-NOTERM",
                Name = "NoTerm",
                CreatedAt = DateTimeOffset.UtcNow,
            };
            db.Customers.AddRange(withTerm, withoutTerm);
            await db.SaveChangesAsync();

            var query = new CustomerQuery(db);
            var dtoWithTerm = await query.GetCustomerAsync(withTerm.Id);
            var dtoWithoutTerm = await query.GetCustomerAsync(withoutTerm.Id);

            Assert.NotNull(dtoWithTerm);
            Assert.Equal(14, dtoWithTerm!.DueDays);
            Assert.NotNull(dtoWithoutTerm);
            Assert.Null(dtoWithoutTerm!.DueDays);
        }
        finally
        {
            await ThrowawayDatabase.DropAsync(dbName);
        }
    }
}
