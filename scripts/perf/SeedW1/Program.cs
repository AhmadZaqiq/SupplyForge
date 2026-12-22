using System.Data;
using System.Security.Cryptography;
using Microsoft.Data.SqlClient;

// --- Special command modes ---
// Safety: every mode that touches a database by name refuses any name that
// does not start with the throwaway prefix "b4_perf_" (measure-w1-w5.sh
// contract). SupplyForge (the dev DB) can therefore never be created,
// seeded or dropped from this tool.
if (args.Length >= 1 && (args[0] == "--create-db" || args[0] == "--drop-db") && args.Length >= 3)
{
    var mode = args[0];
    var mc = args[1];
    var dn = args[2];
    if (!dn.StartsWith("b4_perf_", StringComparison.Ordinal))
    {
        Console.Error.WriteLine($"[SeedW1] ERROR: {mode} refused: database name '{dn}' does not start with 'b4_perf_'.");
        Environment.Exit(1);
    }

    using var master = new SqlConnection(mc);
    await master.OpenAsync();
    using var cmd = master.CreateCommand();
    cmd.CommandText = mode == "--create-db"
        ? $"IF DB_ID(N'{dn}') IS NULL CREATE DATABASE [{dn}]"
        : $"ALTER DATABASE [{dn}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE IF EXISTS [{dn}]";
    cmd.CommandTimeout = 120;
    await cmd.ExecuteNonQueryAsync();
    Console.WriteLine($"[SeedW1] Database '{dn}' {(mode == "--create-db" ? "created" : "dropped")}.");
    return;
}

// W1 single-record read target: any seeded fulfillment order.
if (args.Length >= 2 && args[0] == "--query-fulfillment-id")
{
    var tc = args[1];
    using var qconn = new SqlConnection(tc);
    await qconn.OpenAsync();
    using var cmd = qconn.CreateCommand();
    cmd.CommandText = "SELECT TOP 1 Id FROM fulfillment.FulfillmentOrder ORDER BY CreatedAt, Id";
    var id = await cmd.ExecuteScalarAsync();
    Console.WriteLine(id?.ToString() ?? "");
    return;
}

// W1 list-page target: a Sales Order that has at least one fulfillment order.
if (args.Length >= 2 && args[0] == "--query-sales-order-id")
{
    var tc = args[1];
    using var qconn = new SqlConnection(tc);
    await qconn.OpenAsync();
    using var cmd = qconn.CreateCommand();
    cmd.CommandText = "SELECT TOP 1 fo.SalesOrderId FROM fulfillment.FulfillmentOrder fo ORDER BY fo.CreatedAt, fo.Id";
    var id = await cmd.ExecuteScalarAsync();
    Console.WriteLine(id?.ToString() ?? "");
    return;
}

// W4 dispatch targets: the dispatch-chain fulfillments (SO-PERF-D*), one id
// per line, exactly <count> of them.
if (args.Length >= 3 && args[0] == "--query-dispatch-targets")
{
    var tc = args[1];
    var count = int.Parse(args[2]);
    using var qconn = new SqlConnection(tc);
    await qconn.OpenAsync();
    using var cmd = qconn.CreateCommand();
    cmd.CommandText = @"
SELECT TOP (@count) fo.Id
FROM fulfillment.FulfillmentOrder fo
INNER JOIN sales.SalesOrder so ON so.Id = fo.SalesOrderId
WHERE so.OrderNumber LIKE 'SO-PERF-D%' AND fo.Status = 'Packed'
ORDER BY so.OrderNumber";
    cmd.Parameters.AddWithValue("@count", count);
    using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync())
        Console.WriteLine(reader.GetGuid(0).ToString());
    return;
}

if (args.Length >= 3 && args[0] == "--query-cols")
{
    var tc = args[1];
    var table = args[2];
    using var qconn = new SqlConnection(tc);
    await qconn.OpenAsync();
    using var cmd = qconn.CreateCommand();
    cmd.CommandText = $"SELECT COLUMN_NAME, DATA_TYPE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = '{table.Split('.')[1]}' AND TABLE_SCHEMA = '{table.Split('.')[0]}' ORDER BY ORDINAL_POSITION";
    using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync())
        Console.WriteLine($"{reader.GetString(0)} ({reader.GetString(1)})");
    return;
}

// --seed-auth <target-conn>: create/repair the perf measurement login in the
// throwaway b4_perf_* database: the user row (ADR-004 PBKDF2 hash), the
// company_administrator role mapping (PermissionResolver) and one
// UserBranchScope row per seeded branch (HttpBranchScopeResolver → BRN-011).
// Must run AFTER the Host has started once, because PlatformCatalogueSeed
// creates the roles at startup. Guarded like every write mode.
if (args.Length >= 2 && args[0] == "--seed-auth")
{
    var tc = args[1];
    var authDb = new SqlConnectionStringBuilder(tc).InitialCatalog ?? "";
    if (!authDb.StartsWith("b4_perf_", StringComparison.Ordinal))
    {
        Console.Error.WriteLine($"[SeedW1] ERROR: --seed-auth refused: database '{authDb}' does not start with 'b4_perf_'.");
        Environment.Exit(1);
    }

    using var aconn = new SqlConnection(tc);
    await aconn.OpenAsync();

    Guid roleId;
    using (var rc = aconn.CreateCommand())
    {
        rc.CommandText = "SELECT Id FROM platform.Role WHERE Code = 'company_administrator'";
        var rv = await rc.ExecuteScalarAsync();
        if (rv is not Guid g)
        {
            Console.Error.WriteLine("[SeedW1] ERROR: role 'company_administrator' not found; start the Host once so PlatformCatalogueSeed runs.");
            Environment.Exit(1);
            return;
        }
        roleId = g;
    }

    // Same format as SupplyForge.PlatformCore.Application.Security.PasswordHasher.
    const string perfPassword = "Perf12345!";
    byte[] saltBytes = RandomNumberGenerator.GetBytes(16);
    byte[] hashBytes = Rfc2898DeriveBytes.Pbkdf2(perfPassword, saltBytes, 100_000, HashAlgorithmName.SHA256, 32);
    string storedHash = $"pbkdf2$100000${Convert.ToBase64String(saltBytes)}${Convert.ToBase64String(hashBytes)}";

    using (var uc = aconn.CreateCommand())
    {
        uc.CommandText = @"
IF EXISTS (SELECT 1 FROM platform.[User] WHERE UserName = 'perf')
    UPDATE platform.[User] SET PasswordHash = @hash, IsActive = 1, FailedLoginCount = 0, LockedUntil = NULL
    WHERE UserName = 'perf';
ELSE
    INSERT INTO platform.[User] (Id, UserName, Email, PasswordHash, DisplayName, IsActive, FailedLoginCount, CreatedAt, IsCompanyWide)
    VALUES (NEWID(), 'perf', 'perf@supplyforge.test', @hash, 'Perf Tester', 1, 0, SYSDATETIMEOFFSET(), 0);";
        uc.Parameters.AddWithValue("@hash", storedHash);
        await uc.ExecuteNonQueryAsync();
    }

    Guid perfUserId;
    using (var gc = aconn.CreateCommand())
    {
        gc.CommandText = "SELECT Id FROM platform.[User] WHERE UserName = 'perf'";
        perfUserId = (Guid)(await gc.ExecuteScalarAsync())!;
    }

    using (var rlc = aconn.CreateCommand())
    {
        rlc.CommandText = @"
IF NOT EXISTS (SELECT 1 FROM platform.UserRole WHERE UserId = @uid AND RoleId = @rid)
    INSERT INTO platform.UserRole (UserId, RoleId) VALUES (@uid, @rid);";
        rlc.Parameters.AddWithValue("@uid", perfUserId);
        rlc.Parameters.AddWithValue("@rid", roleId);
        await rlc.ExecuteNonQueryAsync();
    }

    using (var sc = aconn.CreateCommand())
    {
        sc.CommandText = @"
INSERT INTO platform.UserBranchScope (Id, UserId, BranchId, CreatedAt)
SELECT NEWID(), @uid, b.Id, SYSDATETIMEOFFSET()
FROM master_data.Branch b
WHERE b.IsActive = 1
  AND NOT EXISTS (SELECT 1 FROM platform.UserBranchScope s WHERE s.UserId = @uid AND s.BranchId = b.Id);";
        sc.Parameters.AddWithValue("@uid", perfUserId);
        await sc.ExecuteNonQueryAsync();
    }

    using (var pc = aconn.CreateCommand())
    {
        pc.CommandText = @"
SELECT 'user=' + CAST((SELECT COUNT(*) FROM platform.[User] WHERE UserName = 'perf') AS varchar(10))
     + ' roles=' + CAST((SELECT COUNT(*) FROM platform.UserRole WHERE UserId = @uid) AS varchar(10))
     + ' scopes=' + CAST((SELECT COUNT(*) FROM platform.UserBranchScope WHERE UserId = @uid) AS varchar(10));";
        pc.Parameters.AddWithValue("@uid", perfUserId);
        var proof = (string)(await pc.ExecuteScalarAsync())!;
        Console.WriteLine($"[SeedW1] auth {proof}");
    }
    return;
}

var masterConnStr = args.Length > 0 ? args[0] : "Server=localhost,1433;User Id=sa;Password=SupplyForge_Dev_2026!;TrustServerCertificate=True;Encrypt=True;";
var targetConnStr = args.Length > 1 ? args[1] : "Server=localhost,1433;Database=SupplyForge_PerfW1;User Id=sa;Password=SupplyForge_Dev_2026!;TrustServerCertificate=True;Encrypt=True;";
var productCount = args.Length > 2 ? int.Parse(args[2]) : 100_000;
var movementCount = args.Length > 3 ? int.Parse(args[3]) : 1_000_000;
var salesOrderCount = args.Length > 4 ? int.Parse(args[4]) : 50_000;

// Extract database name from target connection string
var targetBuilder = new SqlConnectionStringBuilder(targetConnStr);
var dbName = targetBuilder.InitialCatalog ?? "SupplyForge_PerfW1";

Console.WriteLine($"[SeedW1] Master: {MaskConn(masterConnStr)}");
Console.WriteLine($"[SeedW1] Target: {MaskConn(targetConnStr)}");
Console.WriteLine($"[SeedW1] Products: {productCount:n0}, Movements: {movementCount:n0}, SalesOrders: {salesOrderCount:n0}");

// Validate database name is a throwaway b4_perf_ database
if (!dbName.StartsWith("b4_perf_"))
{
    Console.Error.WriteLine($"[SeedW1] ERROR: database name '{dbName}' does not start with 'b4_perf_'. Refusing to seed a non-throwaway database.");
    Environment.Exit(1);
}

// Database is created via --create-db mode before migrations are applied.
// This mode assumes the database already exists with migrations applied.
using var conn = new SqlConnection(targetConnStr);
await conn.OpenAsync();

var rng = new Random(42);
var now = DateTimeOffset.UtcNow;

var (branchIds, warehouseIds) = await SeedMasterDataAsync(conn, rng, now);
Console.WriteLine("[SeedW1] Master data seeded.");

await SeedProductsAsync(conn, productCount, rng, now);
Console.WriteLine($"[SeedW1] Products seeded: {productCount:n0}.");

await SeedStockMovementsAsync(conn, movementCount, rng, now);
Console.WriteLine($"[SeedW1] StockMovements seeded: {movementCount:n0}.");

await SeedBalancesAndCostsAsync(conn, rng, now);
Console.WriteLine("[SeedW1] Balances and costs seeded.");

var soIds = await SeedSalesAsync(conn, salesOrderCount, rng, now);
Console.WriteLine($"[SeedW1] SalesOrders seeded: {soIds.Count:n0}.");

await SeedFulfillmentOrdersAsync(conn, soIds, branchIds, warehouseIds, rng, now);
Console.WriteLine($"[SeedW1] FulfillmentOrders seeded: {soIds.Count:n0}.");

Console.WriteLine("[SeedW1] Seed complete.");

static string MaskConn(string connStr)
{
    try
    {
        var builder = new SqlConnectionStringBuilder(connStr);
        if (!string.IsNullOrEmpty(builder.Password))
            builder.Password = "*****";
        return builder.ToString();
    }
    catch
    {
        return "[invalid connection string]";
    }
}

static async Task<(List<Guid> BranchIds, List<Guid> WarehouseIds)> SeedMasterDataAsync(SqlConnection conn, Random rng, DateTimeOffset now)
{
    using var bulk = new SqlBulkCopy(conn) { DestinationTableName = "master_data.Company" };
    var dt = new DataTable();
    dt.Columns.Add("Id", typeof(Guid));
    dt.Columns.Add("LegalName", typeof(string));
    dt.Columns.Add("TaxId", typeof(string));
    dt.Columns.Add("Address", typeof(string));
    dt.Columns.Add("Logo", typeof(byte[]));
    dt.Columns.Add("LogoContentType", typeof(string));
    dt.Columns.Add("BaseCurrency", typeof(string));
    dt.Columns.Add("Timezone", typeof(string));
    dt.Columns.Add("FiscalYearStartMonth", typeof(int));
    dt.Columns.Add("DefaultLanguage", typeof(string));
    dt.Columns.Add("IsActive", typeof(bool));
    dt.Columns.Add("CreatedAt", typeof(DateTimeOffset));
    dt.Columns.Add("UpdatedAt", typeof(DateTimeOffset));
    var row = dt.NewRow();
    row["Id"] = Guid.Parse("00000000-0000-0000-0000-000000000001");
    row["LegalName"] = "SupplyForge Perf Test Company";
    row["BaseCurrency"] = "USD";
    row["Timezone"] = "UTC";
    row["FiscalYearStartMonth"] = 1;
    row["DefaultLanguage"] = "en";
    row["IsActive"] = true;
    row["CreatedAt"] = now;
    row["UpdatedAt"] = DBNull.Value;
    dt.Rows.Add(row);
    MapColumns(bulk, dt);
    bulk.WriteToServer(dt);

    bulk.DestinationTableName = "master_data.Branch";
    dt = new DataTable();
    dt.Columns.Add("Id", typeof(Guid));
    dt.Columns.Add("Code", typeof(string));
    dt.Columns.Add("Name", typeof(string));
    dt.Columns.Add("IsActive", typeof(bool));
    dt.Columns.Add("CreatedAt", typeof(DateTimeOffset));
    dt.Columns.Add("UpdatedAt", typeof(DateTimeOffset));
    var branchIds = new List<Guid>();
    var branchCodes = new[] { "BR-01", "BR-02", "BR-03" };
    var branchNames = new[] { "Branch 01", "Branch 02", "Branch 03" };
    for (int i = 0; i < 3; i++)
    {
        var id = Guid.NewGuid();
        branchIds.Add(id);
        var r = dt.NewRow();
        r["Id"] = id;
        r["Code"] = branchCodes[i];
        r["Name"] = branchNames[i];
        r["IsActive"] = true;
        r["CreatedAt"] = now;
        r["UpdatedAt"] = DBNull.Value;
        dt.Rows.Add(r);
    }
    
    MapColumns(bulk, dt);
    bulk.WriteToServer(dt);

    bulk.DestinationTableName = "master_data.Warehouse";
    dt = new DataTable();
    dt.Columns.Add("Id", typeof(Guid));
    dt.Columns.Add("BranchId", typeof(Guid));
    dt.Columns.Add("Code", typeof(string));
    dt.Columns.Add("Name", typeof(string));
    dt.Columns.Add("IsActive", typeof(bool));
    dt.Columns.Add("CreatedAt", typeof(DateTimeOffset));
    dt.Columns.Add("UpdatedAt", typeof(DateTimeOffset));
    var warehouseIds = new List<Guid>();
    for (int b = 0; b < 3; b++)
    {
        for (int w = 0; w < 2; w++)
        {
            var id = Guid.NewGuid();
            warehouseIds.Add(id);
            var r = dt.NewRow();
            r["Id"] = id;
            r["BranchId"] = branchIds[b];
            r["Code"] = $"WH-{b + 1}{w + 1}";
            r["Name"] = $"Warehouse {b + 1}-{w + 1}";
            r["IsActive"] = true;
            r["CreatedAt"] = now;
            r["UpdatedAt"] = DBNull.Value;
            dt.Rows.Add(r);
        }
    }
    
    MapColumns(bulk, dt);
    bulk.WriteToServer(dt);

    bulk.DestinationTableName = "master_data.StorageLocation";
    dt = new DataTable();
    dt.Columns.Add("Id", typeof(Guid));
    dt.Columns.Add("WarehouseId", typeof(Guid));
    dt.Columns.Add("Code", typeof(string));
    dt.Columns.Add("Name", typeof(string));
    dt.Columns.Add("Type", typeof(string));
    dt.Columns.Add("IsBlocked", typeof(bool));
    dt.Columns.Add("IsActive", typeof(bool));
    dt.Columns.Add("CreatedAt", typeof(DateTimeOffset));
    dt.Columns.Add("UpdatedAt", typeof(DateTimeOffset));
    var locationIds = new List<Guid>();
    var locTypes = new[] { "Storage", "Staging", "Quarantine", "Receiving", "Returns" };
    for (int w = 0; w < warehouseIds.Count; w++)
    {
        for (int l = 0; l < 3; l++)
        {
            var id = Guid.NewGuid();
            locationIds.Add(id);
            var r = dt.NewRow();
            r["Id"] = id;
            r["WarehouseId"] = warehouseIds[w];
            r["Code"] = $"LOC-{w + 1}-{l + 1}";
            r["Name"] = $"Location {w + 1}-{l + 1}";
            r["Type"] = locTypes[l % locTypes.Length];
            r["IsBlocked"] = false;
            r["IsActive"] = true;
            r["CreatedAt"] = now;
            r["UpdatedAt"] = DBNull.Value;
            dt.Rows.Add(r);
        }
    }
    
    MapColumns(bulk, dt);
    bulk.WriteToServer(dt);

    bulk.DestinationTableName = "master_data.UnitOfMeasure";
    dt = new DataTable();
    dt.Columns.Add("Id", typeof(Guid));
    dt.Columns.Add("Code", typeof(string));
    dt.Columns.Add("Name", typeof(string));
    dt.Columns.Add("IsActive", typeof(bool));
    dt.Columns.Add("CreatedAt", typeof(DateTimeOffset));
    dt.Columns.Add("UpdatedAt", typeof(DateTimeOffset));
    var uomIds = new List<Guid>();
    for (int i = 0; i < 5; i++)
    {
        var id = Guid.NewGuid();
        uomIds.Add(id);
        var r = dt.NewRow();
        r["Id"] = id;
        r["Code"] = $"UOM-{i + 1}";
        r["Name"] = $"Unit {i + 1}";
        r["IsActive"] = true;
        r["CreatedAt"] = now;
        r["UpdatedAt"] = DBNull.Value;
        dt.Rows.Add(r);
    }
    
    MapColumns(bulk, dt);
    bulk.WriteToServer(dt);

    bulk.DestinationTableName = "master_data.Category";
    dt = new DataTable();
    dt.Columns.Add("Id", typeof(Guid));
    dt.Columns.Add("Code", typeof(string));
    dt.Columns.Add("Name", typeof(string));
    dt.Columns.Add("ParentId", typeof(Guid));
    dt.Columns.Add("IsActive", typeof(bool));
    dt.Columns.Add("CreatedAt", typeof(DateTimeOffset));
    dt.Columns.Add("UpdatedAt", typeof(DateTimeOffset));
    var categoryIds = new List<Guid>();
    for (int i = 0; i < 10; i++)
    {
        var id = Guid.NewGuid();
        categoryIds.Add(id);
        var r = dt.NewRow();
        r["Id"] = id;
        r["Code"] = $"CAT-{i + 1}";
        r["Name"] = $"Category {i + 1}";
        r["ParentId"] = DBNull.Value;
        r["IsActive"] = true;
        r["CreatedAt"] = now;
        r["UpdatedAt"] = DBNull.Value;
        dt.Rows.Add(r);
    }
    
    MapColumns(bulk, dt);
    bulk.WriteToServer(dt);

    return (branchIds, warehouseIds);
}

static async Task SeedProductsAsync(SqlConnection conn, int count, Random rng, DateTimeOffset now)
{
    using var bulk = new SqlBulkCopy(conn) { DestinationTableName = "master_data.Product", BatchSize = 10_000 };
    var dt = new DataTable();
    dt.Columns.Add("Id", typeof(Guid));
    dt.Columns.Add("Code", typeof(string));
    dt.Columns.Add("Name", typeof(string));
    dt.Columns.Add("Description", typeof(string));
    dt.Columns.Add("CategoryId", typeof(Guid));
    dt.Columns.Add("BaseUnitOfMeasureId", typeof(Guid));
    dt.Columns.Add("RequiresInspection", typeof(bool));
    dt.Columns.Add("ReorderPoint", typeof(decimal));
    dt.Columns.Add("LeadTimeDays", typeof(int));
    dt.Columns.Add("DefaultPrice", typeof(decimal));
    dt.Columns.Add("StandardCost", typeof(decimal));
    dt.Columns.Add("Status", typeof(string));
    dt.Columns.Add("CreatedAt", typeof(DateTimeOffset));
    dt.Columns.Add("UpdatedAt", typeof(DateTimeOffset));

    var statuses = new[] { "Active", "Inactive", "Discontinued" };
    var catIds = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid()).ToList();
    var uomIds = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToList();

    for (int i = 0; i < count; i++)
    {
        var r = dt.NewRow();
        r["Id"] = Guid.NewGuid();
        r["Code"] = $"P-{i + 1:D6}";
        r["Name"] = $"Product {i + 1}";
        r["Description"] = DBNull.Value;
        r["CategoryId"] = catIds[rng.Next(catIds.Count)];
        r["BaseUnitOfMeasureId"] = uomIds[rng.Next(uomIds.Count)];
        r["RequiresInspection"] = false;
        r["ReorderPoint"] = 10m;
        r["LeadTimeDays"] = 5;
        r["DefaultPrice"] = Math.Round(rng.Next(1, 1000) + rng.NextDouble(), 2);
        r["StandardCost"] = Math.Round(rng.Next(1, 500) + rng.NextDouble(), 2);
        r["Status"] = statuses[rng.Next(statuses.Length)];
        r["CreatedAt"] = now;
        r["UpdatedAt"] = DBNull.Value;
        dt.Rows.Add(r);

        if (dt.Rows.Count >= bulk.BatchSize)
        {
            
    MapColumns(bulk, dt);
    bulk.WriteToServer(dt);
            dt.Clear();
        }
    }
    if (dt.Rows.Count > 0)
        
    MapColumns(bulk, dt);
    bulk.WriteToServer(dt);
}
static async Task SeedStockMovementsAsync(SqlConnection conn, int count, Random rng, DateTimeOffset now)
{
    using var bulk = new SqlBulkCopy(conn) { DestinationTableName = "inventory.StockMovement", BatchSize = 10_000 };
    var dt = new DataTable();
    dt.Columns.Add("MovementId", typeof(Guid));
    dt.Columns.Add("MovementType", typeof(string));
    dt.Columns.Add("ProductId", typeof(Guid));
    dt.Columns.Add("WarehouseId", typeof(Guid));
    dt.Columns.Add("LocationId", typeof(Guid));
    dt.Columns.Add("Qty", typeof(decimal));
    dt.Columns.Add("UnitCost", typeof(decimal));
    dt.Columns.Add("SourceDocumentType", typeof(string));
    dt.Columns.Add("SourceDocumentId", typeof(Guid));
    dt.Columns.Add("ReversalOfMovementId", typeof(Guid));
    dt.Columns.Add("CreatedAt", typeof(DateTimeOffset));
    dt.Columns.Add("BranchId", typeof(Guid));
    dt.Columns.Add("CorrelationId", typeof(string));
    dt.Columns.Add("CreatedByUserId", typeof(Guid));

    var types = new[] { "Receipt", "Issue", "AdjustmentIn", "AdjustmentOut", "TransferIn", "TransferOut", "OpeningBalance" };
    for (int i = 0; i < count; i++)
    {
        var r = dt.NewRow();
        r["MovementId"] = Guid.NewGuid();
        r["MovementType"] = types[rng.Next(types.Length)];
        r["ProductId"] = Guid.NewGuid();
        r["WarehouseId"] = Guid.NewGuid();
        r["LocationId"] = Guid.NewGuid();
        r["Qty"] = (decimal)Math.Round(rng.Next(-100, 101) + rng.NextDouble(), 4);
        r["UnitCost"] = (decimal)Math.Round(rng.Next(1, 100) + rng.NextDouble(), 8);
        r["SourceDocumentType"] = "OpeningBalance";
        r["SourceDocumentId"] = Guid.NewGuid();
        r["ReversalOfMovementId"] = DBNull.Value;
        r["CreatedAt"] = now.AddSeconds(-rng.Next(0, 365 * 24 * 3600));
        r["BranchId"] = Guid.NewGuid();
        r["CorrelationId"] = DBNull.Value;
        r["CreatedByUserId"] = DBNull.Value;
        dt.Rows.Add(r);

        if (dt.Rows.Count >= bulk.BatchSize)
        {
            
    MapColumns(bulk, dt);
    bulk.WriteToServer(dt);
            dt.Clear();
        }
    }
    if (dt.Rows.Count > 0)
        
    MapColumns(bulk, dt);
    bulk.WriteToServer(dt);
}
static async Task SeedBalancesAndCostsAsync(SqlConnection conn, Random rng, DateTimeOffset now)
{
    using var bulk = new SqlBulkCopy(conn) { DestinationTableName = "inventory.StockBalance", BatchSize = 10_000 };
    var dt = new DataTable();
    dt.Columns.Add("ProductId", typeof(Guid));
    dt.Columns.Add("WarehouseId", typeof(Guid));
    dt.Columns.Add("LocationId", typeof(Guid));
    dt.Columns.Add("OnHand", typeof(decimal));
    dt.Columns.Add("Reserved", typeof(decimal));
    dt.Columns.Add("CreatedAt", typeof(DateTimeOffset));
    dt.Columns.Add("UpdatedAt", typeof(DateTimeOffset));

    using var bulk2 = new SqlBulkCopy(conn) { DestinationTableName = "inventory.ProductCost", BatchSize = 10_000 };
    var dt2 = new DataTable();
    dt2.Columns.Add("ProductId", typeof(Guid));
    dt2.Columns.Add("WarehouseId", typeof(Guid));
    dt2.Columns.Add("AvgCost", typeof(decimal));
    dt2.Columns.Add("QtyOnHand", typeof(decimal));
    dt2.Columns.Add("CreatedAt", typeof(DateTimeOffset));
    dt2.Columns.Add("UpdatedAt", typeof(DateTimeOffset));

    var count = 10_000;
    for (int i = 0; i < count; i++)
    {
        var pid = Guid.NewGuid();
        var wid = Guid.NewGuid();
        var lid = Guid.NewGuid();
        var onHand = (decimal)Math.Round(rng.Next(0, 1000) + rng.NextDouble(), 4);

        var r = dt.NewRow();
        r["ProductId"] = pid;
        r["WarehouseId"] = wid;
        r["LocationId"] = lid;
        r["OnHand"] = onHand;
        r["Reserved"] = 0m;
        r["CreatedAt"] = now;
        r["UpdatedAt"] = DBNull.Value;
        dt.Rows.Add(r);

        var r2 = dt2.NewRow();
        r2["ProductId"] = pid;
        r2["WarehouseId"] = wid;
        r2["AvgCost"] = (decimal)Math.Round(rng.Next(1, 100) + rng.NextDouble(), 8);
        r2["QtyOnHand"] = onHand;
        r2["CreatedAt"] = now;
        r2["UpdatedAt"] = DBNull.Value;
        dt2.Rows.Add(r2);

        if (dt.Rows.Count >= bulk.BatchSize)
        {
            
    MapColumns(bulk, dt);
    bulk.WriteToServer(dt);
            dt.Clear();
            
    MapColumns(bulk2, dt2);
    bulk2.WriteToServer(dt2);
            dt2.Clear();
        }
    }
    if (dt.Rows.Count > 0)
    {
        
    MapColumns(bulk, dt);
    bulk.WriteToServer(dt);
        
    MapColumns(bulk2, dt2);
    bulk2.WriteToServer(dt2);
    }
}

static async Task<List<Guid>> SeedSalesAsync(SqlConnection conn, int count, Random rng, DateTimeOffset now)
{
    using var bulk = new SqlBulkCopy(conn) { DestinationTableName = "sales.SalesOrder", BatchSize = 10_000 };
    var dt = new DataTable();
    dt.Columns.Add("Id", typeof(Guid));
    dt.Columns.Add("OrderNumber", typeof(string));
    dt.Columns.Add("BranchId", typeof(Guid));
    dt.Columns.Add("CustomerId", typeof(Guid));
    dt.Columns.Add("BillingAddressId", typeof(Guid));
    dt.Columns.Add("ShippingAddressId", typeof(Guid));
    dt.Columns.Add("Terms", typeof(string));
    dt.Columns.Add("RequestedDelivery", typeof(DateTimeOffset));
    dt.Columns.Add("Notes", typeof(string));
    dt.Columns.Add("Status", typeof(string));
    dt.Columns.Add("CreatedAt", typeof(DateTimeOffset));
    dt.Columns.Add("UpdatedAt", typeof(DateTimeOffset));
    dt.Columns.Add("ConfirmedAt", typeof(DateTimeOffset));

    var statuses = new[] { "Draft", "Confirmed", "Backordered", "Cancelled" };
    var soIds = new List<Guid>();
    for (int i = 0; i < count; i++)
    {
        var id = Guid.NewGuid();
        soIds.Add(id);
        var r = dt.NewRow();
        r["Id"] = id;
        r["OrderNumber"] = $"SO-{i + 1:D6}";
        r["BranchId"] = Guid.NewGuid();
        r["CustomerId"] = Guid.NewGuid();
        r["BillingAddressId"] = DBNull.Value;
        r["ShippingAddressId"] = DBNull.Value;
        r["Terms"] = DBNull.Value;
        r["RequestedDelivery"] = now.AddDays(rng.Next(1, 30));
        r["Notes"] = DBNull.Value;
        r["Status"] = i % 10 == 0 ? "Confirmed" : "Draft";
        r["CreatedAt"] = now.AddMinutes(-rng.Next(0, 30 * 24 * 60));
        r["UpdatedAt"] = DBNull.Value;
        r["ConfirmedAt"] = i % 10 == 0 ? now.AddMinutes(-rng.Next(0, 60)) : DBNull.Value;
        dt.Rows.Add(r);

        if (dt.Rows.Count >= bulk.BatchSize)
        {
            
    MapColumns(bulk, dt);
    bulk.WriteToServer(dt);
            dt.Clear();
        }
    }
    if (dt.Rows.Count > 0)
        
    MapColumns(bulk, dt);
    bulk.WriteToServer(dt);

    using var bulkLines = new SqlBulkCopy(conn) { DestinationTableName = "sales.SalesOrderLine", BatchSize = 10_000 };
    var dtLines = new DataTable();
    dtLines.Columns.Add("Id", typeof(Guid));
    dtLines.Columns.Add("SalesOrderId", typeof(Guid));
    dtLines.Columns.Add("ProductId", typeof(Guid));
    dtLines.Columns.Add("Qty", typeof(decimal));
    dtLines.Columns.Add("Unit", typeof(string));
    dtLines.Columns.Add("UnitPrice", typeof(decimal));
    dtLines.Columns.Add("Discount", typeof(decimal));
    dtLines.Columns.Add("TaxRate", typeof(decimal));
    dtLines.Columns.Add("NetAmount", typeof(decimal));
    dtLines.Columns.Add("TaxAmount", typeof(decimal));
    dtLines.Columns.Add("TotalAmount", typeof(decimal));
    dtLines.Columns.Add("WarehouseId", typeof(Guid));

    for (int i = 0; i < count; i++)
    {
        var soId = soIds[i];
        int linesPerOrder = rng.Next(1, 4);
        for (int l = 0; l < linesPerOrder; l++)
        {
            var qty = (decimal)Math.Round(rng.Next(1, 100) + rng.NextDouble(), 4);
            var price = (decimal)Math.Round(rng.Next(1, 500) + rng.NextDouble(), 2);
            var discount = (decimal)Math.Round(rng.Next(0, 50) + rng.NextDouble(), 4);
            var net = Math.Round(qty * price, 2);
            var tax = Math.Round(net * 0.2m, 2);
            var total = Math.Round(net + tax - discount, 2);

            var r = dtLines.NewRow();
            r["Id"] = Guid.NewGuid();
            r["SalesOrderId"] = soId;
            r["ProductId"] = Guid.NewGuid();
            r["Qty"] = qty;
            r["Unit"] = "EA";
            r["UnitPrice"] = price;
            r["Discount"] = discount;
            r["TaxRate"] = 0.2m;
            r["NetAmount"] = net;
            r["TaxAmount"] = tax;
            r["TotalAmount"] = total;
            r["WarehouseId"] = Guid.NewGuid();
            dtLines.Rows.Add(r);

            if (dtLines.Rows.Count >= bulkLines.BatchSize)
            {
                MapColumns(bulkLines, dtLines);
                bulkLines.WriteToServer(dtLines);
                dtLines.Clear();
            }
        }
    }
    if (dtLines.Rows.Count > 0)
        MapColumns(bulkLines, dtLines);
    bulkLines.WriteToServer(dtLines);

    return soIds;
}

static async Task SeedFulfillmentOrdersAsync(
    SqlConnection conn,
    IReadOnlyList<Guid> soIds,
    IReadOnlyList<Guid> branchIds,
    IReadOnlyList<Guid> warehouseIds,
    Random rng,
    DateTimeOffset now)
{
    using var bulk = new SqlBulkCopy(conn) { DestinationTableName = "fulfillment.FulfillmentOrder", BatchSize = 10_000 };
    var dt = new DataTable();
    dt.Columns.Add("Id", typeof(Guid));
    dt.Columns.Add("SalesOrderId", typeof(Guid));
    dt.Columns.Add("BranchId", typeof(Guid));
    dt.Columns.Add("WarehouseId", typeof(Guid));
    dt.Columns.Add("Status", typeof(string));
    dt.Columns.Add("RequestedDelivery", typeof(DateTimeOffset));
    dt.Columns.Add("AssignedUserId", typeof(Guid));
    dt.Columns.Add("CreatedAt", typeof(DateTimeOffset));
    dt.Columns.Add("UpdatedAt", typeof(DateTimeOffset));

    var statuses = new[] { "Created", "Picking", "Picked", "Packed", "Dispatched", "Cancelled" };
    for (int i = 0; i < soIds.Count; i++)
    {
        var r = dt.NewRow();
        r["Id"] = Guid.NewGuid();
        // Link to the real seeded Sales Order so GET by-sales-order/{id}
        // returns records (W1 list page), and to a seeded branch/warehouse so
        // the rows are inside the perf user's branch scope (BRN-011).
        r["SalesOrderId"] = soIds[i];
        r["BranchId"] = branchIds[i % branchIds.Count];
        r["WarehouseId"] = warehouseIds[i % warehouseIds.Count];
        r["Status"] = statuses[rng.Next(statuses.Length)];
        r["RequestedDelivery"] = now.AddDays(rng.Next(1, 30));
        r["AssignedUserId"] = DBNull.Value;
        r["CreatedAt"] = now.AddMinutes(-rng.Next(0, 30 * 24 * 60));
        r["UpdatedAt"] = DBNull.Value;
        dt.Rows.Add(r);

        if (dt.Rows.Count >= bulk.BatchSize)
        {
            MapColumns(bulk, dt);
    bulk.WriteToServer(dt);
            dt.Clear();
        }
    }
    if (dt.Rows.Count > 0)
        MapColumns(bulk, dt);
    bulk.WriteToServer(dt);
}

static void MapColumns(SqlBulkCopy bulk, DataTable dt)
{
    bulk.ColumnMappings.Clear();
    foreach (DataColumn col in dt.Columns)
        bulk.ColumnMappings.Add(col.ColumnName, col.ColumnName);
}
