using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Inbound.Infrastructure.Data;
using SupplyForge.Integrations.Infrastructure.Data;
using SupplyForge.Inventory.Infrastructure.Data;
using SupplyForge.MasterData.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Procurement.Infrastructure.Data;
using SupplyForge.Sales.Infrastructure.Data;
using SupplyForge.Shipping.Infrastructure.Data;

namespace SupplyForge.PlatformCore.IntegrationTests;

public class AllMigrationsApplyFromScratchTests
{
    [Fact]
    public async Task NFR_050_AllMigrations_ApplyFromScratch()
    {
        var dbName = ThrowawayDatabase.NewName("AllMig");
        await ThrowawayDatabase.CreateAsync(dbName);
        try
        {
            // Dependency order: PlatformCore -> MasterData -> Inventory ->
            // Integrations -> Procurement -> Inbound -> Finance. Each module
            // owns its schema and its own __EFMigrationsHistory table (ADR-003).
            await using (var db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(dbName)))
            {
                await db.Database.MigrateAsync();
                Assert.False(db.Database.HasPendingModelChanges());
            }

            await using (var db = new MasterDataDbContext(ThrowawayDatabase.MasterData(dbName), SystemBranchScope.Create()))
            {
                await db.Database.MigrateAsync();
                Assert.False(db.Database.HasPendingModelChanges());
            }

            await using (var db = new InventoryDbContext(ThrowawayDatabase.Inventory(dbName), SystemBranchScope.Create()))
            {
                await db.Database.MigrateAsync();
                Assert.False(db.Database.HasPendingModelChanges());
            }

            await using (var db = new IntegrationsDbContext(ThrowawayDatabase.Integrations(dbName)))
            {
                await db.Database.MigrateAsync();
                Assert.False(db.Database.HasPendingModelChanges());
            }

            await using (var db = new ProcurementDbContext(ThrowawayDatabase.Procurement(dbName), SystemBranchScope.Create()))
            {
                await db.Database.MigrateAsync();
                Assert.False(db.Database.HasPendingModelChanges());
            }

            await using (var db = new InboundDbContext(ThrowawayDatabase.Inbound(dbName), SystemBranchScope.Create()))
            {
                await db.Database.MigrateAsync();
                Assert.False(db.Database.HasPendingModelChanges());
            }

            await using (var db = new FinanceDbContext(ThrowawayDatabase.Finance(dbName), SystemBranchScope.Create()))
            {
                await db.Database.MigrateAsync();
                Assert.False(db.Database.HasPendingModelChanges());
            }

            await using (var db = new SalesDbContext(ThrowawayDatabase.Sales(dbName), SystemBranchScope.Create()))
            {
                await db.Database.MigrateAsync();
                Assert.False(db.Database.HasPendingModelChanges());
            }

            await using (var db = new ShippingDbContext(
                ThrowawayDatabase.Shipping(dbName), SystemBranchScope.Create()))
            {
                await db.Database.MigrateAsync();
                Assert.False(db.Database.HasPendingModelChanges());
            }

            await using (var db = new SupplyForge.Fulfillment.Infrastructure.Data.FulfillmentDbContext(ThrowawayDatabase.Fulfillment(dbName), SystemBranchScope.Create()))
            {
                await db.Database.MigrateAsync();
                Assert.False(db.Database.HasPendingModelChanges());
            }

            // IsCompanyWide must exist on platform.User.
            await using var conn = new Microsoft.Data.SqlClient.SqlConnection(ThrowawayDatabase.For(dbName));
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID('platform.User') AND name='IsCompanyWide'";
            var count = (int)(await cmd.ExecuteScalarAsync())!;
            Assert.Equal(1, count);
        }
        finally
        {
            await ThrowawayDatabase.DropAsync(dbName);
        }
    }
}