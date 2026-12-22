using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Reporting.Infrastructure.Data;

namespace SupplyForge.Reporting.IntegrationTests;

/// <summary>
/// Throwaway-database helpers for the B3 Reporting tests.
///
/// <para>
/// The shared development database is never modified and no migration is ever
/// applied to it. Every test here creates its own database, applies the
/// reporting migrations to that database only, and drops it afterwards. Nothing
/// in this class ever opens a connection to the development database.
/// </para>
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
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var master = new SqlConnection(MasterConnectionString());
                await master.OpenAsync();
                await using var cmd = master.CreateCommand();
                cmd.CommandText = $"CREATE DATABASE [{dbName}]";
                cmd.CommandTimeout = 120;
                await cmd.ExecuteNonQueryAsync();
                return;
            }
            catch (SqlException) when (attempt < 3)
            {
                await CleanupAfterFailedInitializeAsync(dbName);
                await Task.Delay(TimeSpan.FromSeconds(attempt));
            }
            catch
            {
                await CleanupAfterFailedInitializeAsync(dbName);
                throw;
            }
        }
    }

    public static async Task DropAsync(string dbName)
    {
        try
        {
            SqlConnection.ClearAllPools();
            await using var master = new SqlConnection(MasterConnectionString());
            await master.OpenAsync();
            await using var cmd = master.CreateCommand();
            cmd.CommandText =
                $"IF DB_ID(N'{dbName}') IS NOT NULL " +
                $"BEGIN " +
                $"  BEGIN TRY ALTER DATABASE [{dbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; END TRY " +
                $"  BEGIN CATCH IF ERROR_NUMBER() NOT IN (5052, 5069) THROW; END CATCH " +
                $"  DROP DATABASE [{dbName}]; " +
                $"END";
            await cmd.ExecuteNonQueryAsync();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"[ThrowawayDatabase] DROP FAILED for '{dbName}': {ex.GetType().Name}: {ex.Message}");
            throw;
        }
    }

    public static async Task CleanupAfterFailedInitializeAsync(string dbName)
    {
        if (string.IsNullOrEmpty(dbName)) return;
        try { await DropAsync(dbName); }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"[ThrowawayDatabase] cleanup drop failed for '{dbName}': {ex.GetType().Name}: {ex.Message}");
        }
    }

    public static DbContextOptions<ReportingDbContext> Reporting(string dbName) =>
        new DbContextOptionsBuilder<ReportingDbContext>()
            .UseSqlServer(For(dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", ReportingDbContext.Schema))
            .Options;

    private static string MasterConnectionString() =>
        new SqlConnectionStringBuilder(ConnectionString) { InitialCatalog = "master" }.ConnectionString;
}
