using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Fulfillment.Infrastructure.Data;

namespace SupplyForge.Fulfillment.IntegrationTests;

/// <summary>
/// Throwaway-database helpers for the A4 Fulfillment integration tests.
/// Every test creates its own database, applies the Fulfillment migration, and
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
        // SHIP-1 PART 0 hardening: CREATE DATABASE exceeded the default 30s
        // command timeout under parallel test load (FULFILL-1 flake in the
        // PLT_052 template build). Explicit 120s timeout + bounded retry on
        // SqlException; the cleanup between attempts drops a timed-out
        // CREATE (which can still complete server-side) so the retry starts
        // clean and a failed create never leaks.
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
                // A timed-out CREATE can still complete server-side. Drop now so
                // a failed create never leaks, then surface the original error.
                await CleanupAfterFailedInitializeAsync(dbName);
                throw;
            }
        }
    }

    public static async Task DropAsync(string dbName)
    {
        try
        {
            // Evict this process's pooled connections first, then single-user
            // with rollback for anything still attached (host child processes
            // included), then drop. The DB_ID guard makes a drop after a
            // failed create (or a second cleanup call) a no-op.
            SqlConnection.ClearAllPools();
            await using var master = new SqlConnection(MasterConnectionString());
            await master.OpenAsync();
            await using var cmd = master.CreateCommand();
            cmd.CommandText =
                $"IF DB_ID(N'{dbName}') IS NOT NULL " +
                $"BEGIN " +
                $"  BEGIN TRY ALTER DATABASE [{dbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; END TRY " +
                $"  BEGIN CATCH IF ERROR_NUMBER() NOT IN (5052, 5069) THROW; END CATCH " + // restoring state: ALTER is not permitted - the DROP below still works
                $"  DROP DATABASE [{dbName}]; " +
                $"END";
            await cmd.ExecuteNonQueryAsync();
        }
        catch (Exception ex)
        {
            // Never swallow a failed drop silently: the database leaks and
            // every later CREATE DATABASE on this server slows down. Log
            // loudly, then let the caller see the failure.
            Console.Error.WriteLine(
                $"[ThrowawayDatabase] DROP FAILED for '{dbName}': {ex.GetType().Name}: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// Best-effort cleanup after a failed InitializeAsync/create: drops the
    /// throwaway database if it exists. Failures are logged, never silent,
    /// and never mask the original initialization error.
    /// </summary>
    public static async Task CleanupAfterFailedInitializeAsync(string dbName)
    {
        if (string.IsNullOrEmpty(dbName))
        {
            return;
        }

        try
        {
            await DropAsync(dbName);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"[ThrowawayDatabase] cleanup drop failed for '{dbName}': {ex.GetType().Name}: {ex.Message}");
        }
    }

    public static async Task<bool> DatabaseExistsAsync(string dbName)
    {
        await using var master = new SqlConnection(MasterConnectionString());
        await master.OpenAsync();
        await using var cmd = master.CreateCommand();
        cmd.CommandText = $"SELECT CASE WHEN DB_ID(N'{dbName}') IS NULL THEN 0 ELSE 1 END";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 1;
    }

    public static DbContextOptions<FulfillmentDbContext> Fulfillment(string dbName) =>
        new DbContextOptionsBuilder<FulfillmentDbContext>()
            .UseSqlServer(For(dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", FulfillmentDbContext.Schema))
            .Options;

    private static string MasterConnectionString() =>
        new SqlConnectionStringBuilder(ConnectionString) { InitialCatalog = "master" }.ConnectionString;
}