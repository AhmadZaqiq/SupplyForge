using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Shipping.Infrastructure.Data;

namespace SupplyForge.Shipping.IntegrationTests;

/// <summary>
/// Throwaway-database helpers for the A4 Shipping integration tests.
/// Every test creates its own database, applies the Shipping migration, and
/// drops it afterwards. The shared development database is never modified.
/// </summary>
internal static class ThrowawayDatabase
{
    private static readonly string ConnectionString =
        new SqlConnectionStringBuilder
        {
            DataSource = "localhost,1433",
            UserID = "sa",
            Password = Environment.GetEnvironmentVariable("SF_SA_PASSWORD") ?? "SupplyForge_Dev_2026!",
            TrustServerCertificate = true,
            Encrypt = true,
        }.ConnectionString;

    public static string NewName(string prefix) => $"SupplyForge_{prefix}_{Guid.NewGuid():N}";

    public static string For(string dbName) =>
        new SqlConnectionStringBuilder(ConnectionString) { InitialCatalog = dbName }.ConnectionString;

    public static async Task CreateAsync(string dbName)
    {
        await using var master = new SqlConnection(MasterConnectionString());
        await master.OpenAsync();
        await using var cmd = master.CreateCommand();
        cmd.CommandText = $"CREATE DATABASE [{dbName}]";
        await cmd.ExecuteNonQueryAsync();
    }

    public static async Task DropAsync(string dbName)
    {
        await using var master = new SqlConnection(MasterConnectionString());
        await master.OpenAsync();
        await using var cmd = master.CreateCommand();
        cmd.CommandText =
            $"ALTER DATABASE [{dbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{dbName}];";
        await cmd.ExecuteNonQueryAsync();
    }

    public static DbContextOptions<ShippingDbContext> Shipping(string dbName) =>
        new DbContextOptionsBuilder<ShippingDbContext>()
            .UseSqlServer(For(dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", ShippingDbContext.Schema))
            .Options;

    private static string MasterConnectionString() =>
        new SqlConnectionStringBuilder(ConnectionString) { InitialCatalog = "master" }.ConnectionString;
}