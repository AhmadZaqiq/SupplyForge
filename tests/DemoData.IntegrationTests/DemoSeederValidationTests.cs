using Microsoft.Data.SqlClient;
using SupplyForge.DemoDataGenerator;
using Xunit;

namespace SupplyForge.DemoData.IntegrationTests;

/// <summary>
/// NFR-052: validation boundary for the demo generator's throwaway-database guard.
/// These tests are pure validation: they never connect to SQL Server or create a database.
/// </summary>
public sealed class DemoSeederValidationTests
{
    private const string MasterConnectionString =
        "Server=localhost,1433;Database=master;User ID=sa;Password=unused;TrustServerCertificate=True;Encrypt=True";

    [Fact(DisplayName = "NFR-052 Generator rejects a normal production database name")]
    public async Task DemoSeeder_RejectsProductionDatabaseName()
    {
        string targetConnectionString = BuildConnectionString("SupplyForge");

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => DemoSeeder.SeedAsync(MasterConnectionString, targetConnectionString));

        Assert.Contains("must start with 'b4_demo_'", ex.Message);
    }

    [Fact(DisplayName = "NFR-052 Generator rejects a name without the throwaway prefix")]
    public async Task DemoSeeder_RejectsNameWithoutPrefix()
    {
        string targetConnectionString = BuildConnectionString("demodata_abc");

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => DemoSeeder.SeedAsync(MasterConnectionString, targetConnectionString));

        Assert.Contains("must start with 'b4_demo_'", ex.Message);
    }

    [Fact(DisplayName = "NFR-052 Generator rejects a database name with an empty suffix")]
    public async Task DemoSeeder_RejectsEmptySuffix()
    {
        string targetConnectionString = BuildConnectionString("b4_demo_");

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => DemoSeeder.SeedAsync(MasterConnectionString, targetConnectionString));

        Assert.Contains("suffix after 'b4_demo_'", ex.Message);
    }

    [Theory(DisplayName = "NFR-052 Generator rejects SQL metacharacters in the target database name")]
    [InlineData("b4_demo_x]")]
    [InlineData("b4_demo_x']; DROP DATABASE master--")]
    [InlineData("b4_demo_x;DROP TABLE master")]
    [InlineData("b4_demo_x]];DROP DATABASE master")]
    [InlineData("b4_demo_x\" OR \"1\"=\"1")]
    [InlineData("b4_demo_x--")]
    [InlineData("b4_demo_x/y")]
    [InlineData("b4_demo_x y")]
    [InlineData("b4_demo_x,y")]
    [InlineData("b4_demo_x=y")]
    [InlineData("b4_demo_x\\")]
    public async Task DemoSeeder_RejectsTargetNamesWithSqlMetacharacters(string databaseName)
    {
        string targetConnectionString = BuildConnectionString(databaseName);

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => DemoSeeder.SeedAsync(MasterConnectionString, targetConnectionString));

        Assert.Contains("letters, digits and underscores", ex.Message);
    }

    [Fact(DisplayName = "NFR-052 Generator rejects a target database name longer than 128 characters")]
    public async Task DemoSeeder_RejectsOverlongTargetDatabaseName()
    {
        string databaseName = "b4_demo_" + new string('a', 121);
        string targetConnectionString = BuildConnectionString(databaseName);

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => DemoSeeder.SeedAsync(MasterConnectionString, targetConnectionString));

        Assert.Contains("suffix after 'b4_demo_'", ex.Message);
    }

    [Fact(DisplayName = "NFR-052 Generator rejects master and target referencing the same database")]
    public async Task DemoSeeder_RejectsSameMasterAndTargetDatabase()
    {
        string connectionString = BuildConnectionString("b4_demo_ok");

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => DemoSeeder.SeedAsync(connectionString, connectionString));

        Assert.Contains("different databases", ex.Message);
    }

    [Fact(DisplayName = "NFR-052 Generator rejects a master/target server mismatch")]
    public async Task DemoSeeder_RejectsMasterTargetServerMismatch()
    {
        string targetConnectionString = BuildConnectionString("b4_demo_ok", "localhost,1434");

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => DemoSeeder.SeedAsync(MasterConnectionString, targetConnectionString));

        Assert.Contains("same SQL Server instance", ex.Message);
    }

    [Fact(DisplayName = "NFR-052 Generator rejects a malformed master connection string")]
    public async Task DemoSeeder_RejectsMalformedMasterConnectionString()
    {
        const string masterConnectionString =
            "Server=localhost,1433;Database=master;NotARealKeyword=1";

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => DemoSeeder.SeedAsync(masterConnectionString, BuildConnectionString("b4_demo_ok")));

        Assert.Contains("malformed master connection string", ex.Message);
    }

    [Fact(DisplayName = "NFR-052 Generator rejects a malformed target connection string")]
    public async Task DemoSeeder_RejectsMalformedTargetConnectionString()
    {
        const string targetConnectionString =
            "Server=localhost,1433;Initial Catalog=b4_demo_ok;NotARealKeyword=1";

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => DemoSeeder.SeedAsync(MasterConnectionString, targetConnectionString));

        Assert.Contains("malformed target connection string", ex.Message);
    }

    [Fact(DisplayName = "NFR-052 Generator rejects a target connection string without a database name")]
    public async Task DemoSeeder_RejectsTargetWithoutDatabaseName()
    {
        const string targetConnectionString = "Server=localhost,1433;User ID=sa;Password=unused";

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => DemoSeeder.SeedAsync(MasterConnectionString, targetConnectionString));

        Assert.Contains("must start with 'b4_demo_'", ex.Message);
    }

    [Fact(DisplayName = "NFR-052 Generator rejects a file-based target connection string")]
    public async Task DemoSeeder_RejectsFileBasedTargetConnectionString()
    {
        SqlConnectionStringBuilder builder = new SqlConnectionStringBuilder
        {
            DataSource = "localhost,1433",
            InitialCatalog = "b4_demo_ok",
            AttachDBFilename = @"C:\data\b4_demo_ok.mdf",
            UserID = "sa",
            Password = "unused",
        };
        string targetConnectionString = builder.ConnectionString;

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => DemoSeeder.SeedAsync(MasterConnectionString, targetConnectionString));

        Assert.Contains("file-based target connection string", ex.Message);
    }

    private static string BuildConnectionString(string databaseName, string dataSource = "localhost,1433")
    {
        SqlConnectionStringBuilder builder = new SqlConnectionStringBuilder
        {
            DataSource = dataSource,
            InitialCatalog = databaseName,
            UserID = "sa",
            Password = "unused",
            TrustServerCertificate = true,
            Encrypt = true,
        };

        return builder.ConnectionString;
    }
}