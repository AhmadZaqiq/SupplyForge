using Microsoft.Data.SqlClient;
using SupplyForge.DemoDataGenerator;
using Xunit;

namespace SupplyForge.DemoData.IntegrationTests;

/// <summary>
/// NFR-052: demo/load data generator — verifies that <see cref="DemoSeeder"/> can
/// seed a minimal coherent demo dataset into a throwaway SQL Server database,
/// applies all migrations, enforces the throwaway-database guard, and produces
/// referentially coherent demo data across Master Data, Inventory, Sales,
/// Fulfillment and Finance.
/// </summary>
public sealed class DemoDataGeneratorTests : IAsyncLifetime
{
    private static readonly string MasterConnectionString =
        new SqlConnectionStringBuilder
        {
            DataSource = "localhost,1433",
            InitialCatalog = "master",
            UserID = "sa",
            Password = Environment.GetEnvironmentVariable("SF_SA_PASSWORD") ?? "SupplyForge_Dev_2026!",
            TrustServerCertificate = true,
            Encrypt = true,
        }.ConnectionString;

    private string _targetConnectionString = string.Empty;
    private string _dbName = string.Empty;

    public async Task InitializeAsync()
    {
        _dbName = $"b4_demo_demodata_{Guid.NewGuid():N}";
        _targetConnectionString =
            new SqlConnectionStringBuilder
            {
                DataSource = "localhost,1433",
                InitialCatalog = _dbName,
                UserID = "sa",
                Password = Environment.GetEnvironmentVariable("SF_SA_PASSWORD") ?? "SupplyForge_Dev_2026!",
                TrustServerCertificate = true,
                Encrypt = true,
            }.ConnectionString;

        await DemoSeeder.SeedAsync(MasterConnectionString, _targetConnectionString);
    }

    public async Task DisposeAsync()
    {
        try
        {
            await using var master = new SqlConnection(MasterConnectionString);
            await master.OpenAsync();
            using var cmd = master.CreateCommand();
            cmd.CommandText =
                $"IF DB_ID(N'{_dbName}') IS NOT NULL " +
                $"BEGIN " +
                $"  BEGIN TRY ALTER DATABASE [{_dbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; END TRY " +
                $"  BEGIN CATCH IF ERROR_NUMBER() NOT IN (5052, 5069) THROW; END CATCH " +
                $"  DROP DATABASE [{_dbName}]; " +
                $"END";
            cmd.CommandTimeout = 120;
            await cmd.ExecuteNonQueryAsync();
        }
        catch
        {
            // Best-effort cleanup of the throwaway database.
        }
    }

    private static async Task<long> Count(SqlConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync()!);
    }

    private static async Task<decimal> ScalarDecimal(SqlConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToDecimal(await cmd.ExecuteScalarAsync()!);
    }

    [Fact(DisplayName = "NFR-052 Demo generator seeds a minimal coherent dataset across modules")]
    public async Task DemoGenerator_SeedsMinimalCoherentDataset()
    {
        await using var conn = new SqlConnection(_targetConnectionString);
        await conn.OpenAsync();

        Assert.Equal(1, await Count(conn, "SELECT COUNT(*) FROM master_data.Company"));
        Assert.Equal(3, await Count(conn, "SELECT COUNT(*) FROM master_data.Branch"));
        Assert.Equal(3, await Count(conn, "SELECT COUNT(*) FROM master_data.Warehouse"));
        Assert.Equal(3, await Count(conn, "SELECT COUNT(*) FROM master_data.StorageLocation"));
        Assert.Equal(3, await Count(conn, "SELECT COUNT(*) FROM master_data.Product"));
        Assert.True(await Count(conn, "SELECT COUNT(*) FROM inventory.StockMovement") > 0);
        Assert.True(await Count(conn, "SELECT COUNT(*) FROM inventory.StockBalance") > 0);
        Assert.Equal(1, await Count(conn, "SELECT COUNT(*) FROM sales.SalesOrder"));
        Assert.Equal(1, await Count(conn, "SELECT COUNT(*) FROM sales.SalesOrderLine"));
        Assert.Equal(1, await Count(conn, "SELECT COUNT(*) FROM fulfillment.FulfillmentOrder"));
        Assert.Equal(1, await Count(conn, "SELECT COUNT(*) FROM fulfillment.Dispatch"));
        Assert.Equal(1, await Count(conn, "SELECT COUNT(*) FROM finance.CustomerInvoice"));
        Assert.Equal(1, await Count(conn, "SELECT COUNT(*) FROM finance.CustomerInvoiceLine"));
    }

    [Fact(DisplayName = "NFR-052 Demo data is referentially coherent")]
    public async Task DemoData_IsReferentiallyCoherent()
    {
        await using var conn = new SqlConnection(_targetConnectionString);
        await conn.OpenAsync();

        // Sales order line references an existing sales order.
        var lineWithoutOrder = await Count(conn,
            @"SELECT COUNT(*) FROM sales.SalesOrderLine l
              WHERE NOT EXISTS (SELECT 1 FROM sales.SalesOrder o WHERE o.Id = l.SalesOrderId)");
        Assert.Equal(0, lineWithoutOrder);

        // Invoice line references an existing invoice.
        var lineWithoutInvoice = await Count(conn,
            @"SELECT COUNT(*) FROM finance.CustomerInvoiceLine l
              WHERE NOT EXISTS (SELECT 1 FROM finance.CustomerInvoice i WHERE i.Id = l.InvoiceId)");
        Assert.Equal(0, lineWithoutInvoice);

        // Invoice total equals the sum of its lines.
        var invoiceTotal = await ScalarDecimal(conn, "SELECT TotalAmount FROM finance.CustomerInvoice");
        var linesTotal = await ScalarDecimal(conn, "SELECT SUM(TotalAmount) FROM finance.CustomerInvoiceLine");
        Assert.Equal(invoiceTotal, linesTotal);

        // Dispatch references an existing fulfillment order and sales order.
        var dispatchWithoutFulfillment = await Count(conn,
            @"SELECT COUNT(*) FROM fulfillment.Dispatch d
              WHERE NOT EXISTS (SELECT 1 FROM fulfillment.FulfillmentOrder f WHERE f.Id = d.FulfillmentOrderId)");
        Assert.Equal(0, dispatchWithoutFulfillment);
    }

    [Fact(DisplayName = "NFR-052 Generator refuses a non-throwaway database")]
    public async Task Generator_RefusesNonThrowawayDatabase()
    {
        var badConnectionString =
            new SqlConnectionStringBuilder
            {
                DataSource = "localhost,1433",
                InitialCatalog = "SupplyForge",
                UserID = "sa",
                Password = Environment.GetEnvironmentVariable("SF_SA_PASSWORD") ?? "SupplyForge_Dev_2026!",
                TrustServerCertificate = true,
                Encrypt = true,
            }.ConnectionString;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => DemoSeeder.SeedAsync(MasterConnectionString, badConnectionString));
        Assert.Contains("b4_demo_", ex.Message);
    }
}
