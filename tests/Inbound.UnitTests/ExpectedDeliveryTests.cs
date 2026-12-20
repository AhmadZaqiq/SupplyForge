using Microsoft.EntityFrameworkCore;
using SupplyForge.Inbound.Domain;
using SupplyForge.Inbound.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Security;

namespace SupplyForge.Inbound.UnitTests;

/// <summary>
/// Unit tests for the Inbound domain entities (INB-001, DM-2/DM-4/DM-5).
/// Uses the EF InMemory provider.
/// Requirement IDs are included in every test name (NFR-051).
/// </summary>
public sealed class ExpectedDeliveryTests
{
    private static InboundDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<InboundDbContext>()
            .UseInMemoryDatabase($"inbound-{Guid.NewGuid():N}")
            .Options;
        return new InboundDbContext(options, SystemBranchScope.Create());
    }

    [Fact]
    public async Task INB_001_ExpectedDelivery_DefaultsToOpenStatus()
    {
        await using var db = NewContext();
        var delivery = new ExpectedDelivery
        {
            Id = Guid.NewGuid(),
            PurchaseOrderId = Guid.NewGuid(),
            BranchId = Guid.NewGuid(),
            ExpectedDate = DateTimeOffset.UtcNow.AddDays(3),
            WarehouseId = Guid.NewGuid(),
            SupplierId = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.ExpectedDeliveries.Add(delivery);
        await db.SaveChangesAsync();

        var saved = await db.ExpectedDeliveries.FirstAsync(d => d.Id == delivery.Id);
        Assert.Equal(ExpectedDeliveryStatus.Open, saved.Status);
    }

    [Fact]
    public async Task INB_001_ExpectedDelivery_CanAddLines()
    {
        await using var db = NewContext();
        var delivery = new ExpectedDelivery
        {
            Id = Guid.NewGuid(),
            PurchaseOrderId = Guid.NewGuid(),
            BranchId = Guid.NewGuid(),
            ExpectedDate = DateTimeOffset.UtcNow.AddDays(3),
            WarehouseId = Guid.NewGuid(),
            SupplierId = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow,
            Lines =
            {
                new ExpectedDeliveryLine
                {
                    Id = Guid.NewGuid(),
                    ProductId = Guid.NewGuid(),
                    ExpectedQty = 10m,
                    ReceivedQty = 0m,
                    Unit = "EA",
                },
                new ExpectedDeliveryLine
                {
                    Id = Guid.NewGuid(),
                    ProductId = Guid.NewGuid(),
                    ExpectedQty = 5m,
                    ReceivedQty = 2m,
                    Unit = "KG",
                },
            },
        };
        db.ExpectedDeliveries.Add(delivery);
        await db.SaveChangesAsync();

        var saved = await db.ExpectedDeliveries
            .Include(d => d.Lines)
            .FirstAsync(d => d.Id == delivery.Id);
        Assert.Equal(2, saved.Lines.Count);
        Assert.Equal(10m, saved.Lines.First(l => l.Unit == "EA").ExpectedQty);
        Assert.Equal(2m, saved.Lines.First(l => l.Unit == "KG").ReceivedQty);
    }

    [Fact]
    public void INB_001_ExpectedDeliveryStatus_Constants()
    {
        Assert.Equal("Open", ExpectedDeliveryStatus.Open);
        Assert.Equal("Cancelled", ExpectedDeliveryStatus.Cancelled);
        Assert.Equal("Closed", ExpectedDeliveryStatus.Closed);
    }

    [Fact]
    public async Task DM_2_ExpectedDeliveryLine_ExpectedQtyScale4()
    {
        await using var db = NewContext();
        var delivery = new ExpectedDelivery
        {
            Id = Guid.NewGuid(),
            PurchaseOrderId = Guid.NewGuid(),
            BranchId = Guid.NewGuid(),
            ExpectedDate = DateTimeOffset.UtcNow.AddDays(3),
            WarehouseId = Guid.NewGuid(),
            SupplierId = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow,
        };
        delivery.Lines.Add(new ExpectedDeliveryLine
        {
            Id = Guid.NewGuid(),
            ProductId = Guid.NewGuid(),
            ExpectedQty = 10.1234m,
            ReceivedQty = 0m,
            Unit = "EA",
        });
        db.ExpectedDeliveries.Add(delivery);
        await db.SaveChangesAsync();

        var saved = await db.ExpectedDeliveryLines.FirstAsync();
        Assert.Equal(10.1234m, saved.ExpectedQty);
    }

    [Fact]
    public async Task DM_4_ExpectedDelivery_CrossModuleReferencesAreGuids()
    {
        await using var db = NewContext();
        var poId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var delivery = new ExpectedDelivery
        {
            Id = Guid.NewGuid(),
            PurchaseOrderId = poId,
            BranchId = branchId,
            ExpectedDate = DateTimeOffset.UtcNow.AddDays(3),
            WarehouseId = warehouseId,
            SupplierId = supplierId,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.ExpectedDeliveries.Add(delivery);
        await db.SaveChangesAsync();

        var saved = await db.ExpectedDeliveries.FirstAsync(d => d.Id == delivery.Id);
        Assert.Equal(poId, saved.PurchaseOrderId);
        Assert.Equal(branchId, saved.BranchId);
        Assert.Equal(warehouseId, saved.WarehouseId);
        Assert.Equal(supplierId, saved.SupplierId);
    }

    #region INB-002: Past-expected deliveries flagged

    [Fact]
    public void INB_002_IsPastExpected_PastDate_Open_ReturnsTrue()
    {
        var delivery = new ExpectedDelivery
        {
            Id = Guid.NewGuid(),
            PurchaseOrderId = Guid.NewGuid(),
            BranchId = Guid.NewGuid(),
            ExpectedDate = DateTimeOffset.UtcNow.AddDays(-1),
            WarehouseId = Guid.NewGuid(),
            SupplierId = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow,
            Status = ExpectedDeliveryStatus.Open,
        };
        Assert.True(delivery.IsPastExpected);
    }

    [Fact]
    public void INB_002_IsPastExpected_FutureDate_Open_ReturnsFalse()
    {
        var delivery = new ExpectedDelivery
        {
            Id = Guid.NewGuid(),
            PurchaseOrderId = Guid.NewGuid(),
            BranchId = Guid.NewGuid(),
            ExpectedDate = DateTimeOffset.UtcNow.AddDays(3),
            WarehouseId = Guid.NewGuid(),
            SupplierId = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow,
            Status = ExpectedDeliveryStatus.Open,
        };
        Assert.False(delivery.IsPastExpected);
    }

    [Fact]
    public void INB_002_IsPastExpected_PastDate_Closed_ReturnsFalse()
    {
        var delivery = new ExpectedDelivery
        {
            Id = Guid.NewGuid(),
            PurchaseOrderId = Guid.NewGuid(),
            BranchId = Guid.NewGuid(),
            ExpectedDate = DateTimeOffset.UtcNow.AddDays(-1),
            WarehouseId = Guid.NewGuid(),
            SupplierId = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow,
            Status = ExpectedDeliveryStatus.Closed,
        };
        Assert.False(delivery.IsPastExpected);
    }

    [Fact]
    public void INB_002_IsPastExpected_PastDate_Cancelled_ReturnsFalse()
    {
        var delivery = new ExpectedDelivery
        {
            Id = Guid.NewGuid(),
            PurchaseOrderId = Guid.NewGuid(),
            BranchId = Guid.NewGuid(),
            ExpectedDate = DateTimeOffset.UtcNow.AddDays(-1),
            WarehouseId = Guid.NewGuid(),
            SupplierId = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow,
            Status = ExpectedDeliveryStatus.Cancelled,
        };
        Assert.False(delivery.IsPastExpected);
    }

    #endregion
}
