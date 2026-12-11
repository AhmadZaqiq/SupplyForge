using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Inbound.Infrastructure.Data;
using SupplyForge.Integrations.Infrastructure.Data;
using SupplyForge.Inventory.Infrastructure.Data;
using SupplyForge.MasterData.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Procurement.Infrastructure.Data;

namespace SupplyForge.PlatformCore.IntegrationTests;

/// <summary>
/// Throwaway-database helpers for PlatformCore integration tests.
///
/// The shared development database is never modified and no migration is ever
/// applied to it. Every test therefore works on its own database named
/// SupplyForge_<prefix>_<guid> and drops it afterwards. The base
/// connection string carries no default catalog on purpose: no connection built
/// here can name the development database — every caller sets
/// <see cref="InitialCatalog"/> explicitly (<see cref="For"/> or
/// <see cref="MasterConnectionString"/>).
///
/// Speed (A1-11): creating + migrating + seeding per test cost 8–10 minutes.
/// The schema/seed work now happens exactly once per test run: a template is
/// built with <see cref="CreateMigratedSeededAsync"/>, backed up, and every
/// test restores that backup into its own database (<see cref="CreateClonedAsync"/>)
/// — one identical copy of a migrated database, at RESTORE speed instead of
/// migration speed. The template database itself is dropped as soon as the
/// backup file exists, so even a killed test host cannot leak a database.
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

    /// <summary>Unique name — no user input ever reaches the SQL below.</summary>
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

    /// <summary>
    /// The ONE reusable migrate+seed helper: creates <paramref name="dbName"/>,
    /// applies every migration the PlatformCore integration tests rely on
    /// (PlatformCore + Integrations + MasterData, each with its own
    /// <c>__EFMigrationsHistory</c> schema) and seeds the platform catalogue
    /// (permissions + system roles) that Host startup would seed — roles are
    /// not part of any migration. Used to build the per-run template and by
    /// any fixture that needs roles/permissions.
    /// </summary>
    public static async Task CreateMigratedSeededAsync(string dbName)
    {
        await CreateAsync(dbName);

        await using (var platformCore = new PlatformCoreDbContext(PlatformCore(dbName)))
        {
            await platformCore.Database.MigrateAsync();
            await new PlatformCatalogueSeed(platformCore, TimeProvider.System).EnsureSeededAsync();
        }

        await using var integrations = new IntegrationsDbContext(Integrations(dbName));
        await integrations.Database.MigrateAsync();

        await using var masterData = new MasterDataDbContext(MasterData(dbName), SystemBranchScope.Create());
        await masterData.Database.MigrateAsync();
    }

    /// <summary>
    /// Per-test setup: a full copy of the migrated+seeded template (identical
    /// schema and catalogue seed, zero user data), restored into its own new
    /// database. First call builds the template for the whole test run.
    /// </summary>
    public static async Task CreateClonedAsync(string dbName)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var (backupFile, logicalFiles) = await TemplateAsync();

        var moves = new List<string>(logicalFiles.Count);
        for (var i = 0; i < logicalFiles.Count; i++)
        {
            var (logicalName, extension) = logicalFiles[i];
            // Physical paths must not collide with any other database's files.
            moves.Add($"MOVE N'{logicalName}' TO N'/var/opt/mssql/data/{dbName}_{i}{extension}'");
        }

        await using var master = new SqlConnection(MasterConnectionString());
        await master.OpenAsync();
        try
        {
            await using var cmd = master.CreateCommand();
            cmd.CommandTimeout = 120;
            cmd.CommandText =
                $"RESTORE DATABASE [{dbName}] FROM DISK = N'{backupFile}' WITH REPLACE, {string.Join(", ", moves)}";
            await cmd.ExecuteNonQueryAsync();
        }
        catch
        {
            // A failed restore must not leak the target database — and note
            // xUnit does not call DisposeAsync when InitializeAsync throws.
            await CleanupAfterFailedInitializeAsync(dbName);
            throw;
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

    public static DbContextOptions<PlatformCoreDbContext> PlatformCore(string dbName) =>
        new DbContextOptionsBuilder<PlatformCoreDbContext>()
            .UseSqlServer(For(dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", PlatformCoreDbContext.Schema))
            .Options;

    public static DbContextOptions<IntegrationsDbContext> Integrations(string dbName) =>
        new DbContextOptionsBuilder<IntegrationsDbContext>()
            .UseSqlServer(For(dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", IntegrationsDbContext.Schema))
            .Options;

    public static DbContextOptions<MasterDataDbContext> MasterData(string dbName) =>
        new DbContextOptionsBuilder<MasterDataDbContext>()
            .UseSqlServer(For(dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", MasterDataDbContext.Schema))
            .Options;

    public static DbContextOptions<InventoryDbContext> Inventory(string dbName) =>
        new DbContextOptionsBuilder<InventoryDbContext>()
            .UseSqlServer(For(dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", InventoryDbContext.Schema))
            .Options;

    public static DbContextOptions<ProcurementDbContext> Procurement(string dbName) =>
        new DbContextOptionsBuilder<ProcurementDbContext>()
            .UseSqlServer(For(dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", ProcurementDbContext.Schema))
            .Options;

    public static DbContextOptions<InboundDbContext> Inbound(string dbName) =>
        new DbContextOptionsBuilder<InboundDbContext>()
            .UseSqlServer(For(dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", InboundDbContext.Schema))
            .Options;

    public static DbContextOptions<FinanceDbContext> Finance(string dbName) =>
        new DbContextOptionsBuilder<FinanceDbContext>()
            .UseSqlServer(For(dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", FinanceDbContext.Schema))
            .Options;

    public static DbContextOptions<SupplyForge.Sales.Infrastructure.Data.SalesDbContext> Sales(string dbName) =>
        new DbContextOptionsBuilder<SupplyForge.Sales.Infrastructure.Data.SalesDbContext>()
            .UseSqlServer(For(dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", SupplyForge.Sales.Infrastructure.Data.SalesDbContext.Schema))
            .Options;

    public static DbContextOptions<SupplyForge.Shipping.Infrastructure.Data.ShippingDbContext> Shipping(string dbName) =>
        new DbContextOptionsBuilder<SupplyForge.Shipping.Infrastructure.Data.ShippingDbContext>()
            .UseSqlServer(For(dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", SupplyForge.Shipping.Infrastructure.Data.ShippingDbContext.Schema))
            .Options;

    public static DbContextOptions<SupplyForge.Fulfillment.Infrastructure.Data.FulfillmentDbContext> Fulfillment(string dbName) =>
        new DbContextOptionsBuilder<SupplyForge.Fulfillment.Infrastructure.Data.FulfillmentDbContext>()
            .UseSqlServer(For(dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", SupplyForge.Fulfillment.Infrastructure.Data.FulfillmentDbContext.Schema))
            .Options;

    private static string MasterConnectionString() =>
        new SqlConnectionStringBuilder(ConnectionString) { InitialCatalog = "master" }.ConnectionString;

    // --- per-run template (build once, restore per test) ---

    private static readonly SemaphoreSlim TemplateGate = new(1, 1);
    private static string? _templateBackupFile;
    private static List<(string LogicalName, string Extension)>? _templateFiles;

    private static async Task<(string BackupFile, List<(string, string)> LogicalFiles)> TemplateAsync()
    {
        if (_templateBackupFile is not null && _templateFiles is not null)
        {
            return (_templateBackupFile, _templateFiles);
        }

        await TemplateGate.WaitAsync();
        try
        {
            if (_templateBackupFile is null || _templateFiles is null)
            {
                var templateStarted = System.Diagnostics.Stopwatch.StartNew();
                var templateDb = NewName("Template");
                string? folder = null;
                try
                {
                    await CreateMigratedSeededAsync(templateDb);

                    // A dedicated folder: template backups of this run live
                    // only here, so process-exit cleanup never touches
                    // anything else.
                    folder = $"/var/opt/mssql/data/sf_template_{Guid.NewGuid():N}";
                    await ExecOnMasterAsync($"EXEC master.dbo.xp_create_subdir N'{folder}';");

                    var backupFile = $"{folder}/{templateDb}.bak";
                    await ExecOnMasterAsync(
                        $"BACKUP DATABASE [{templateDb}] TO DISK = N'{backupFile}' WITH INIT, COPY_ONLY;");

                    var logicalFiles = await ListBackupFilesAsync(backupFile);

                    // The backup exists — drop the template database
                    // immediately so this run only ever holds test databases,
                    // never a template.
                    await DropAsync(templateDb);

                    var cleanupFolder = folder;
                    _templateBackupFile = backupFile;
                    _templateFiles = logicalFiles;
                    AppDomain.CurrentDomain.ProcessExit += (_, _) => CleanupTemplateFolder(cleanupFolder);
                }
                catch
                {
                    // A failed template build must not leak the database.
                    await CleanupAfterFailedInitializeAsync(templateDb);
                    if (folder is not null)
                    {
                        CleanupTemplateFolder(folder);
                    }

                    throw;
                }
            }

            return (_templateBackupFile, _templateFiles);
        }
        finally
        {
            TemplateGate.Release();
        }
    }

    private static async Task<List<(string LogicalName, string Extension)>> ListBackupFilesAsync(
        string backupFile)
    {
        var files = new List<(string, string)>();
        await using var master = new SqlConnection(MasterConnectionString());
        await master.OpenAsync();
        await using var cmd = master.CreateCommand();
        cmd.CommandText = $"RESTORE FILELISTONLY FROM DISK = N'{backupFile}';";
        await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.Default);
        while (await reader.ReadAsync())
        {
            // Columns in this order: 0 LogicalName, 1 PhysicalName.
            files.Add((reader.GetString(0), Path.GetExtension(reader.GetString(1))));
        }

        return files;
    }

    private static void CleanupTemplateFolder(string folder)
    {
        // Best effort at process exit: the folder only contains this run's
        // .bak files. A leftover file is not a leftover database.
        try
        {
            ExecOnMasterAsync(
                    $"EXEC master.dbo.xp_delete_file 0, N'{folder}/', N'bak', " +
                    $"N'{DateTime.UtcNow.AddDays(1):yyyy-MM-dd HH:mm:ss}';")
                .GetAwaiter()
                .GetResult();
        }
        catch
        {
            // Never fail the test host on cleanup.
        }
    }

    private static async Task ExecOnMasterAsync(string sql)
    {
        await using var master = new SqlConnection(MasterConnectionString());
        await master.OpenAsync();
        await using var cmd = master.CreateCommand();
        cmd.CommandText = sql;
        // SHIP-1 PART 0: BACKUP/xp_create_subdir ran at the default 30s
        // timeout under parallel load — same hardening as CreateAsync.
        cmd.CommandTimeout = 120;
        await cmd.ExecuteNonQueryAsync();
    }

}
