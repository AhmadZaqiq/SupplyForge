using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using SupplyForge.Fulfillment;
using SupplyForge.Fulfillment.Contracts;
using SupplyForge.Fulfillment.Infrastructure;
using SupplyForge.Fulfillment.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Security;

namespace SupplyForge.Fulfillment.IntegrationTests;

/// <summary>
/// FUL-035: Dispatch carries DispatchStatus only; does not embed invoice financial
/// status. Contract, entity, EF metadata, and SQL schema tests proving the
/// boundary between Fulfillment (dispatch status) and Finance (invoice status).
/// </summary>
public sealed class FUL_035_DispatchStatusOnlyTests : IAsyncLifetime
{
    private readonly string _dbName;

    public FUL_035_DispatchStatusOnlyTests()
    {
        _dbName = ThrowawayDatabase.NewName("FUL035");
    }

    public async Task InitializeAsync()
    {
        try
        {
            await ThrowawayDatabase.CreateAsync(_dbName);
            await using var db = new FulfillmentDbContext(
                ThrowawayDatabase.Fulfillment(_dbName), SystemBranchScope.Create());
            await db.Database.MigrateAsync();
            Assert.False(db.Database.HasPendingModelChanges());
        }
        catch
        {
            await ThrowawayDatabase.CleanupAfterFailedInitializeAsync(_dbName);
            throw;
        }
    }

    public Task DisposeAsync() => ThrowawayDatabase.DropAsync(_dbName);

    // ── Allowlists: exact property sets for each type. ──────────────────

    private static readonly string[] DispatchEntityProperties =
    [
        "Id", "FulfillmentOrderId", "SalesOrderId", "BranchId", "CustomerId",
        "CarrierId", "TrackingNumber", "Status", "DispatchedAt",
        "DispatchedByUserId", "RowVersion", "Lines",
    ];

    private static readonly string[] DispatchNoteDtoProperties =
    [
        "DispatchId", "DispatchNumber", "DispatchedAt", "Status",
        "CustomerId", "CustomerCode", "CustomerName",
        "SalesOrderId", "SalesOrderNumber",
        "WarehouseId", "WarehouseCode", "WarehouseName",
        "CarrierId", "CarrierCode", "CarrierName",
        "TrackingNumber", "DispatchedByUserId", "Lines",
    ];

    private static readonly string[] PackingSlipDtoProperties =
    [
        "DispatchId", "DispatchNumber", "DispatchedAt", "Status",
        "CustomerId", "CustomerCode", "CustomerName",
        "SalesOrderId", "SalesOrderNumber",
        "WarehouseId", "WarehouseCode", "WarehouseName",
        "CarrierId", "CarrierCode", "CarrierName",
        "TrackingNumber", "DispatchedByUserId", "Lines", "Packages",
    ];

    // ── 1. DTO contract: no invoice/financial properties ────────────────

    [Fact]
    public void FUL_035_Contract_DispatchNoteDto_HasNoInvoiceFinancialProperties()
    {
        var actual = typeof(DispatchNoteDto).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name).OrderBy(n => n).ToArray();
        var expected = DispatchNoteDtoProperties.OrderBy(n => n).ToArray();

        Assert.Equal(expected, actual);

        // Explicitly forbidden property names (defense in depth).
        var forbidden = new[]
        {
            "InvoiceStatus", "InvoiceGenerationStatus", "InvoiceId", "InvoiceNumber",
            "AmountOwed", "AmountPaid", "InvoiceAmount", "FinancialStatus",
            "InvoiceGeneration", "PaymentStatus", "CreditStatus",
        };
        foreach (var name in forbidden)
        {
            Assert.Null(typeof(DispatchNoteDto).GetProperty(name));
        }
    }

    [Fact]
    public void FUL_035_Contract_PackingSlipDto_HasNoInvoiceFinancialProperties()
    {
        var actual = typeof(PackingSlipDto).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name).OrderBy(n => n).ToArray();
        var expected = PackingSlipDtoProperties.OrderBy(n => n).ToArray();

        Assert.Equal(expected, actual);

        var forbidden = new[]
        {
            "InvoiceStatus", "InvoiceGenerationStatus", "InvoiceId", "InvoiceNumber",
            "AmountOwed", "AmountPaid", "InvoiceAmount", "FinancialStatus",
            "InvoiceGeneration", "PaymentStatus", "CreditStatus",
        };
        foreach (var name in forbidden)
        {
            Assert.Null(typeof(PackingSlipDto).GetProperty(name));
        }
    }

    // ── 2. Dispatch entity: no invoice/financial properties ─────────────

    [Fact]
    public void FUL_035_Entity_Dispatch_HasNoInvoiceFinancialProperties()
    {
        var actual = typeof(Dispatch).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name).OrderBy(n => n).ToArray();
        var expected = DispatchEntityProperties.OrderBy(n => n).ToArray();

        Assert.Equal(expected, actual);

        var forbidden = new[]
        {
            "InvoiceStatus", "InvoiceGenerationStatus", "InvoiceId", "InvoiceNumber",
            "AmountOwed", "AmountPaid", "InvoiceAmount", "FinancialStatus",
            "InvoiceGeneration", "PaymentStatus", "CreditStatus",
        };
        foreach (var name in forbidden)
        {
            Assert.Null(typeof(Dispatch).GetProperty(name));
        }
    }

    [Fact]
    public void FUL_035_Entity_Dispatch_StatusPropertyExistsAndIsString()
    {
        var prop = typeof(Dispatch).GetProperty("Status");
        Assert.NotNull(prop);
        Assert.Equal(typeof(string), prop!.PropertyType);
        Assert.Equal("Dispatched", new Dispatch().Status);
    }

    // ── 3. EF Core metadata: no invoice/financial columns ──────────────

    [Fact]
    public void FUL_035_EfMetadata_Dispatch_HasNoInvoiceFinancialColumns()
    {
        using var db = new FulfillmentDbContext(
            ThrowawayDatabase.Fulfillment(_dbName), SystemBranchScope.Create());
        var entityType = db.Model.FindEntityType(typeof(Dispatch));
        Assert.NotNull(entityType);

        var columnNames = entityType!.GetProperties()
            .Select(p => p.GetColumnName())
            .Where(n => n is not null)
            .Select(n => n!)
            .ToList();

        var forbidden = new[]
        {
            "InvoiceStatus", "InvoiceGenerationStatus", "InvoiceId", "InvoiceNumber",
            "AmountOwed", "AmountPaid", "InvoiceAmount", "FinancialStatus",
            "InvoiceGeneration", "PaymentStatus", "CreditStatus",
        };
        foreach (var name in forbidden)
        {
            Assert.DoesNotContain(name, columnNames, StringComparer.OrdinalIgnoreCase);
        }

        // Status column must exist.
        Assert.Contains("Status", columnNames);
    }

    // ── 4. Actual SQL schema: no invoice/financial columns ─────────────

    [Fact]
    public async Task FUL_035_SqlSchema_Dispatch_HasNoInvoiceFinancialColumns()
    {
        await using var conn = new Microsoft.Data.SqlClient.SqlConnection(
            ThrowawayDatabase.For(_dbName));
        await conn.OpenAsync();

        var columns = new List<string>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                "SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS " +
                "WHERE TABLE_SCHEMA = 'fulfillment' AND TABLE_NAME = 'Dispatch'";
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                columns.Add(reader.GetString(0));
            }
        }

        Assert.NotEmpty(columns);
        Assert.Contains("Status", columns);

        var forbidden = new[]
        {
            "InvoiceStatus", "InvoiceGenerationStatus", "InvoiceId", "InvoiceNumber",
            "AmountOwed", "AmountPaid", "InvoiceAmount", "FinancialStatus",
            "InvoiceGeneration", "PaymentStatus", "CreditStatus",
        };
        foreach (var name in forbidden)
        {
            Assert.DoesNotContain(columns, c =>
                c.Equals(name, StringComparison.OrdinalIgnoreCase));
        }
    }

    // ── 5. Status correctly represented in DTO ─────────────────────────

    [Fact]
    public void FUL_035_Contract_DispatchNoteDto_StatusIsString()
    {
        var prop = typeof(DispatchNoteDto).GetProperty("Status");
        Assert.NotNull(prop);
        Assert.Equal(typeof(string), prop!.PropertyType);
    }

    [Fact]
    public void FUL_035_Contract_PackingSlipDto_StatusIsString()
    {
        var prop = typeof(PackingSlipDto).GetProperty("Status");
        Assert.NotNull(prop);
        Assert.Equal(typeof(string), prop!.PropertyType);
    }
}
