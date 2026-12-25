using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace SupplyForge.DemoDataGenerator;

public static class DemoSeeder
{
    private const string ThrowawayPrefix = "b4_demo_";

    public static async Task SeedAsync(string masterConnectionString, string targetConnectionString)
    {
        var builder = new SqlConnectionStringBuilder(targetConnectionString);
        var dbName = builder.InitialCatalog ?? "";
        if (!dbName.StartsWith(ThrowawayPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"[DemoSeeder] Refusing to seed non-throwaway database '{dbName}'. " +
                $"Database name must start with '{ThrowawayPrefix}'.");
        }

        EnsureDatabase(masterConnectionString, dbName);

        await ApplyMigrationsAsync(targetConnectionString);
        await SeedAsync(targetConnectionString);

        Console.WriteLine($"[DemoSeeder] Demo data seeded into throwaway database '{dbName}'.");
    }

    private static void EnsureDatabase(string masterConnectionString, string dbName)
    {
        using var master = new SqlConnection(masterConnectionString);
        master.Open();
        using var cmd = master.CreateCommand();
        cmd.CommandText =
            $"IF DB_ID(N'{dbName}') IS NULL CREATE DATABASE [{dbName}]";
        cmd.CommandTimeout = 120;
        cmd.ExecuteNonQuery();
    }

    private static async Task ApplyMigrationsAsync(string connectionString)
    {
        await MigrateModuleAsync<SupplyForge.MasterData.Infrastructure.Data.MasterDataDbContext>(connectionString);
        await MigrateModuleAsync<SupplyForge.Inventory.Infrastructure.Data.InventoryDbContext>(connectionString);
        await MigrateModuleAsync<SupplyForge.Sales.Infrastructure.Data.SalesDbContext>(connectionString);
        await MigrateModuleAsync<SupplyForge.Fulfillment.Infrastructure.Data.FulfillmentDbContext>(connectionString);
        await MigrateModuleAsync<SupplyForge.Finance.Infrastructure.Data.FinanceDbContext>(connectionString);
    }

    private static async Task MigrateModuleAsync<TContext>(string connectionString)
        where TContext : DbContext
    {
        var options = new DbContextOptionsBuilder<TContext>().UseSqlServer(connectionString).Options;
        using var ctx = (TContext)Activator.CreateInstance(typeof(TContext), options, null)!;
        await ctx.Database.MigrateAsync();
    }

    private static async Task SeedAsync(string connectionString)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();

        var now = DateTimeOffset.UtcNow;
        var companyId = Guid.NewGuid();
        var branchIds = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var warehouseIds = new List<Guid>();
        var locationIds = new List<Guid>();
        var uomId = Guid.NewGuid();
        var categoryId = Guid.NewGuid();
        var productIds = new List<Guid>();
        var customerId = Guid.NewGuid();
        var addressId = Guid.NewGuid();

        SeedMasterData(conn, now, companyId, branchIds, warehouseIds, locationIds, uomId, categoryId, productIds, customerId, addressId);
        SeedInventory(conn, now, branchIds, warehouseIds, locationIds, productIds);
        SeedSales(conn, now, branchIds, warehouseIds, productIds, customerId, addressId, out var salesOrderId, out var salesOrderLineId, out var productId);
        SeedFulfillment(conn, now, branchIds, warehouseIds, salesOrderId, customerId, out var fulfillmentOrderId, out var dispatchId);
        SeedFinance(conn, now, branchIds, customerId, salesOrderId, dispatchId, salesOrderLineId, productId);
    }

    private static void SeedMasterData(
        SqlConnection conn, DateTimeOffset now, Guid companyId, Guid[] branchIds,
        List<Guid> warehouseIds, List<Guid> locationIds, Guid uomId, Guid categoryId,
        List<Guid> productIds, Guid customerId, Guid addressId)
    {
        Exec(conn, @"INSERT INTO master_data.Company (Id, LegalName, TaxId, Address, BaseCurrency, Timezone, FiscalYearStartMonth, DefaultLanguage, IsActive, CreatedAt, UpdatedAt)
VALUES (@Id, 'SupplyForge Demo Co', 'DEMO-001', 'Demo City', 'USD', 'UTC', 1, 'en', 1, @now, @now)",
            ("@Id", companyId), ("@now", now));

        var branchCodes = new[] { "BR-01", "BR-02", "BR-03" };
        var branchNames = new[] { "Branch 01", "Branch 02", "Branch 03" };
        for (var i = 0; i < 3; i++)
        {
            var bid = branchIds[i];
            Exec(conn, @"INSERT INTO master_data.Branch (Id, Code, Name, IsActive, CreatedAt, UpdatedAt)
VALUES (@id, @code, @name, 1, @now, @now)", ("@id", bid), ("@code", branchCodes[i]), ("@name", branchNames[i]), ("@now", now));

            var wid = Guid.NewGuid();
            warehouseIds.Add(wid);
            Exec(conn, @"INSERT INTO master_data.Warehouse (Id, BranchId, Code, Name, IsActive, CreatedAt, UpdatedAt)
VALUES (@id, @branchId, @code, @name, 1, @now, @now)",
                ("@id", wid), ("@branchId", bid), ("@code", $"WH-{i + 1}-A"), ("@name", $"Warehouse {i + 1}-A"), ("@now", now));

            var lid = Guid.NewGuid();
            locationIds.Add(lid);
            Exec(conn, @"INSERT INTO master_data.StorageLocation (Id, WarehouseId, Code, Name, Type, IsBlocked, IsActive, CreatedAt, UpdatedAt)
VALUES (@id, @warehouseId, 'LOC-A', 'Location A', 'Storage', 0, 1, @now, @now)",
                ("@id", lid), ("@warehouseId", wid), ("@now", now));
        }

        Exec(conn, @"INSERT INTO master_data.UnitOfMeasure (Id, Code, Name, IsActive, CreatedAt, UpdatedAt)
VALUES (@id, 'UOM-1', 'Unit', 1, @now, @now)", ("@id", uomId), ("@now", now));
        Exec(conn, @"INSERT INTO master_data.Category (Id, Code, Name, ParentId, IsActive, CreatedAt, UpdatedAt)
VALUES (@id, 'CAT-1', 'Category 1', NULL, 1, @now, @now)", ("@id", categoryId), ("@now", now));

        var productCodes = new[] { "P-DEMO-001", "P-DEMO-002", "P-DEMO-003" };
        for (var i = 0; i < 3; i++)
        {
            var pid = Guid.NewGuid();
            productIds.Add(pid);
            Exec(conn, @"INSERT INTO master_data.Product (Id, Code, Name, Description, CategoryId, BaseUnitOfMeasureId, RequiresInspection, ReorderPoint, LeadTimeDays, DefaultPrice, StandardCost, Status, CreatedAt, UpdatedAt)
VALUES (@id, @code, @name, NULL, @categoryId, @uomId, 0, 10, 5, 100.00, 60.00, 'Active', @now, @now)",
                ("@id", pid), ("@code", productCodes[i]), ("@name", $"Demo Product {i + 1}"),
                ("@categoryId", categoryId), ("@uomId", uomId), ("@now", now));
        }
    }

    private static void SeedInventory(
        SqlConnection conn, DateTimeOffset now, Guid[] branchIds,
        List<Guid> warehouseIds, List<Guid> locationIds, List<Guid> productIds)
    {
        var productId = productIds[0];
        var warehouseId = warehouseIds[0];
        var locationId = locationIds[0];
        var movementId = Guid.NewGuid();

        Exec(conn, @"INSERT INTO inventory.StockMovement (MovementId, MovementType, ProductId, WarehouseId, LocationId, Qty, UnitCost, SourceDocumentType, SourceDocumentId, ReversalOfMovementId, CreatedAt, BranchId, CorrelationId, CreatedByUserId)
VALUES (@movementId, 'Receipt', @productId, @warehouseId, @locationId, 100, 60, 'Opening', NULL, NULL, @now, @branchId, NULL, NULL)",
            ("@movementId", movementId), ("@productId", productId), ("@warehouseId", warehouseId), ("@locationId", locationId),
            ("@now", now), ("@branchId", branchIds[0]));

        Exec(conn, @"INSERT INTO inventory.StockBalance (ProductId, WarehouseId, LocationId, OnHand, Reserved, CreatedAt, UpdatedAt)
VALUES (@productId, @warehouseId, @locationId, 100, 0, @now, @now)",
            ("@productId", productId), ("@warehouseId", warehouseId), ("@locationId", locationId), ("@now", now));

        Exec(conn, @"INSERT INTO inventory.ProductCost (ProductId, WarehouseId, AvgCost, QtyOnHand, CreatedAt, UpdatedAt)
VALUES (@productId, @warehouseId, 60, 100, @now, @now)",
            ("@productId", productId), ("@warehouseId", warehouseId), ("@now", now));
    }

    private static void SeedSales(
        SqlConnection conn, DateTimeOffset now, Guid[] branchIds,
        List<Guid> warehouseIds, List<Guid> productIds, Guid customerId, Guid addressId,
        out Guid salesOrderId, out Guid salesOrderLineId, out Guid productId)
    {
        salesOrderId = Guid.NewGuid();
        salesOrderLineId = Guid.NewGuid();
        productId = productIds[0];
        var warehouseId = warehouseIds[0];

        Exec(conn, @"INSERT INTO sales.SalesOrder (Id, OrderNumber, BranchId, CustomerId, BillingAddressId, ShippingAddressId, Terms, RequestedDelivery, Notes, Status, CreatedAt, UpdatedAt, ConfirmedAt)
VALUES (@id, 'SO-DEMO-001', @branchId, @customerId, @addressId, @addressId, 'Net30', @requestedDelivery, NULL, 'Draft', @now, @now, NULL)",
            ("@id", salesOrderId), ("@branchId", branchIds[0]), ("@customerId", customerId), ("@addressId", addressId),
            ("@requestedDelivery", now.AddDays(7)), ("@now", now));

        Exec(conn, @"INSERT INTO sales.SalesOrderLine (Id, SalesOrderId, ProductId, Qty, Unit, UnitPrice, Discount, TaxRate, NetAmount, TaxAmount, TotalAmount, WarehouseId)
VALUES (@id, @salesOrderId, @productId, 10, 'UOM-1', 100, 0, 0.20, 1000, 200, 1200, @warehouseId)",
            ("@id", salesOrderLineId), ("@salesOrderId", salesOrderId), ("@productId", productId), ("@warehouseId", warehouseId));
    }

    private static void SeedFulfillment(
        SqlConnection conn, DateTimeOffset now, Guid[] branchIds,
        List<Guid> warehouseIds, Guid salesOrderId, Guid customerId,
        out Guid fulfillmentOrderId, out Guid dispatchId)
    {
        fulfillmentOrderId = Guid.NewGuid();
        dispatchId = Guid.NewGuid();
        var warehouseId = warehouseIds[0];

        Exec(conn, @"INSERT INTO fulfillment.FulfillmentOrder (Id, SalesOrderId, BranchId, WarehouseId, Status, RequestedDelivery, AssignedUserId, CreatedAt, UpdatedAt)
VALUES (@id, @salesOrderId, @branchId, @warehouseId, 'Packed', @requestedDelivery, NULL, @now, @now)",
            ("@id", fulfillmentOrderId), ("@salesOrderId", salesOrderId), ("@branchId", branchIds[0]),
            ("@warehouseId", warehouseId), ("@requestedDelivery", now.AddDays(7)), ("@now", now));

        Exec(conn, @"INSERT INTO fulfillment.Dispatch (Id, FulfillmentOrderId, SalesOrderId, BranchId, CustomerId, Status, DispatchedAt, DispatchedByUserId)
VALUES (@id, @fulfillmentOrderId, @salesOrderId, @branchId, @customerId, 'Shipped', @now, NULL)",
            ("@id", dispatchId), ("@fulfillmentOrderId", fulfillmentOrderId), ("@salesOrderId", salesOrderId),
            ("@branchId", branchIds[0]), ("@customerId", customerId), ("@now", now));
    }

    private static void SeedFinance(
        SqlConnection conn, DateTimeOffset now, Guid[] branchIds,
        Guid customerId, Guid salesOrderId, Guid dispatchId, Guid salesOrderLineId, Guid productId)
    {
        var invoiceId = Guid.NewGuid();
        var invoiceLineId = Guid.NewGuid();

        Exec(conn, @"INSERT INTO finance.CustomerInvoice (Id, InvoiceNumber, DispatchId, SalesOrderId, BranchId, CustomerId, InvoiceDate, DueDate, Subtotal, TaxAmount, ShippingAmount, TotalAmount, Status, CreatedAt, UpdatedAt)
VALUES (@id, 'INV-DEMO-001', @dispatchId, @salesOrderId, @branchId, @customerId, @now, @dueDate, 1000, 200, 0, 1200, 'Issued', @now, @now)",
            ("@id", invoiceId), ("@dispatchId", dispatchId), ("@salesOrderId", salesOrderId), ("@branchId", branchIds[0]),
            ("@customerId", customerId), ("@dueDate", now.AddDays(30)), ("@now", now));

        Exec(conn, @"INSERT INTO finance.CustomerInvoiceLine (Id, InvoiceId, SalesOrderLineId, ProductId, Qty, UnitPrice, Discount, TaxRate, NetAmount, TaxAmount, TotalAmount)
VALUES (@id, @invoiceId, @salesOrderLineId, @productId, 10, 100, 0, 0.20, 1000, 200, 1200)",
            ("@id", invoiceLineId), ("@invoiceId", invoiceId), ("@salesOrderLineId", salesOrderLineId),
            ("@productId", productId));
    }

    private static void Exec(SqlConnection conn, string sql, params (string name, object? value)[] parameters)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }
        cmd.ExecuteNonQuery();
    }
}
