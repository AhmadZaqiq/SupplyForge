using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SupplyForge.Fulfillment;
using SupplyForge.Fulfillment.Contracts;
using SupplyForge.Fulfillment.Infrastructure;
using SupplyForge.Fulfillment.Infrastructure.Data;
using SupplyForge.MasterData.Domain;
using SupplyForge.MasterData.Infrastructure.Data;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;

namespace SupplyForge.Fulfillment.IntegrationTests;

/// <summary>
/// FUL-022 packing slip: HTML/print output generated from existing dispatch,
/// package and master-data records. Read-only, branch-scoped, HTML-encoded.
/// Requirement IDs in test names (NFR-051). Service-level on real SQL Server
/// throwaway databases.
/// </summary>
public sealed class FUL_022_PackingSlipIntegrationTests : IAsyncLifetime
{
    private readonly FulfillmentTestFixture _fx = new();

    public Task InitializeAsync() => _fx.InitializeAsync();

    public Task DisposeAsync() => _fx.DisposeAsync();

    private async Task SeedMasterAsync()
    {
        await using var md = new MasterDataDbContext(_fx.MasterDataOptions(), SystemBranchScope.Create());
        if (!await md.Products.AnyAsync(p => p.Id == _fx.Product1Id))
        {
            var uom = new UnitOfMeasure
            {
                Id = Guid.NewGuid(),
                Code = "EA",
                Name = "Each",
                CreatedAt = DateTimeOffset.UtcNow,
            };
            md.UnitsOfMeasure.Add(uom);
            md.Products.Add(new Product
            {
                Id = _fx.Product1Id,
                Code = "PROD-PACK",
                Name = "Packing Product",
                Status = "Active",
                BaseUnitOfMeasureId = uom.Id,
                DefaultPrice = 10m,
                CreatedAt = DateTimeOffset.UtcNow,
            });
        }

        if (!await md.Customers.AnyAsync(c => c.Id == _fx.CustomerId))
        {
            md.Customers.Add(new Customer
            {
                Id = _fx.CustomerId,
                Code = "CUST-PACK",
                Name = "Packing Customer",
                Status = "Active",
                CreditLimit = 100000m,
                CreatedAt = DateTimeOffset.UtcNow,
            });
        }

        await md.SaveChangesAsync();
    }

    private async Task<(Guid DispatchId, Guid SalesOrderId, Guid FulfillmentOrderId, Guid SalesOrderLineId)> CreatePackedDispatchedAsync(
        IServiceScope scope,
        int packedQty,
        int? dispatchedQty,
        string prefix)
    {
        await SeedMasterAsync();

        var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();
        var query = scope.ServiceProvider.GetRequiredService<IFulfillmentQuery>();

        var soId = await _fx.SeedConfirmedOrderAsync(
            [(_fx.Product1Id, _fx.Warehouse1Id, _fx.LocationA1Id, packedQty)]);
        await _fx.SeedBalanceAsync(_fx.Product1Id, _fx.Warehouse1Id, _fx.LocationA1Id, packedQty + 10m, packedQty);

        var orderId = (await service.CreateFromSalesOrderAsync(soId, $"{prefix}-create")).Single();
        await service.ClaimAsync(orderId, $"{prefix}-claim");
        var line = (await query.GetOrderAsync(orderId))!.Lines.Single();
        await service.ConfirmPickAsync(orderId, line.Id, packedQty, null, $"{prefix}-pick");
        await service.CreatePackageAsync(
            orderId,
            [new FulfillmentService.PackageLineInput(line.SalesOrderLineId, packedQty)],
            $"{prefix}-pack",
            code: $"PKG-{prefix}",
            weightKg: 2.5m,
            lengthCm: 30m,
            widthCm: 20m,
            heightCm: 10m);

        var dispatchId = dispatchedQty is null
            ? await service.DispatchAsync(orderId, null, $"{prefix}-disp", carrierId: _fx.CarrierId, trackingNumber: $"TRACK-{prefix}")
            : await service.DispatchAsync(
                orderId,
                [new FulfillmentService.DispatchLineInput(line.SalesOrderLineId, dispatchedQty.Value)],
                $"{prefix}-disp",
                carrierId: _fx.CarrierId,
                trackingNumber: $"TRACK-{prefix}");

        return (dispatchId, soId, orderId, line.SalesOrderLineId);
    }

    [Fact]
    public async Task FUL_022_Integration_PackingSlip_ReturnsHtmlWithDispatchLinesAndPackages()
    {
        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var (dispatchId, _, _, salesOrderLineId) = await CreatePackedDispatchedAsync(scope, 5, null, "full");

        var query = scope.ServiceProvider.GetRequiredService<IDispatchQuery>();
        var dto = await query.GetPackingSlipAsync(dispatchId);

        Assert.NotNull(dto);
        Assert.Equal(dispatchId, dto.DispatchId);
        Assert.Equal("Dispatched", dto.Status);
        Assert.Equal(5m, dto.Lines.Single().Qty);
        Assert.Equal(_fx.Product1Id, dto.Lines.Single().ProductId);
        Assert.Equal(salesOrderLineId, dto.Lines.Single().SalesOrderLineId);
        Assert.Equal("Packing Customer", dto.CustomerName);
        Assert.Equal("Packing Product", dto.Lines.Single().ProductName);

        var package = dto.Packages.Single();
        Assert.Equal("PKG-full", package.Code);
        Assert.Equal(2.5m, package.WeightKg);
        Assert.Equal(30m, package.LengthCm);
        Assert.Equal(20m, package.WidthCm);
        Assert.Equal(10m, package.HeightCm);
        Assert.Equal(5m, package.Lines.Single().Qty);
        Assert.Equal("Packing Product", package.Lines.Single().ProductName);

        var html = PackingSlipRenderer.Render(dto);
        Assert.Contains("<!DOCTYPE html>", html);
        Assert.Contains("Packing Slip", html);
        Assert.Contains(dto.DispatchNumber, html);
        Assert.Contains("Packing Customer", html);
        Assert.Contains("Packing Product", html);
        Assert.Contains("PKG-full", html);
        Assert.Contains("2.5 kg", html);
        Assert.Contains("30 x 20 x 10", html);
        Assert.Contains("<td class=\"qty\">5</td>", html);
        Assert.Contains("x 5", html);
        Assert.Contains("Dispatch quantities are the quantities shipped on this dispatch", html);
    }

    [Fact]
    public async Task FUL_022_Integration_PackingSlip_PartialDispatchShowsDispatchedQtyNotPackedQty()
    {
        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var (dispatchId, _, _, _) = await CreatePackedDispatchedAsync(scope, 10, 3, "partial");

        var query = scope.ServiceProvider.GetRequiredService<IDispatchQuery>();
        var dto = await query.GetPackingSlipAsync(dispatchId);

        Assert.NotNull(dto);
        Assert.Equal(3m, dto.Lines.Single().Qty);
        Assert.Equal(10m, dto.Packages.Single().Lines.Single().Qty);

        var html = PackingSlipRenderer.Render(dto);
        Assert.Contains("<td class=\"qty\">3</td>", html);
        Assert.DoesNotContain("<td class=\"qty\">10</td>", html);
        Assert.Contains("x 10", html);
    }

    [Fact]
    public async Task FUL_022_Integration_PackingSlip_RespectsBranchScope()
    {
        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var (dispatchId, _, _, _) = await CreatePackedDispatchedAsync(scope, 5, null, "branch");

        using var otherScope = _fx.CreateScope(_fx.BranchScope(Guid.NewGuid()));
        var query = otherScope.ServiceProvider.GetRequiredService<IDispatchQuery>();
        Assert.Null(await query.GetPackingSlipAsync(dispatchId));
    }

    [Fact]
    public async Task FUL_022_Integration_PackingSlip_UnknownDispatch_ReturnsNull()
    {
        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var query = scope.ServiceProvider.GetRequiredService<IDispatchQuery>();

        Assert.Null(await query.GetPackingSlipAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task FUL_022_Integration_PackingSlip_EncodesDynamicHtmlValues()
    {
        var dto = new PackingSlipDto(
            Guid.NewGuid(),
            "DISP-123",
            DateTimeOffset.UtcNow,
            "Dispatched",
            _fx.CustomerId,
            "CUST<script>",
            "Customer <script>alert(1)</script>",
            Guid.NewGuid(),
            "SO-<script>",
            _fx.Warehouse1Id,
            "WH<1>",
            "Warehouse <Main>",
            Guid.NewGuid(),
            "CARR",
            "Carrier & Co.",
            "TRACK-1",
            _fx.UserId,
            [
                new PackingSlipLineDto(Guid.NewGuid(), _fx.Product1Id, "PROD<1>", null, 5m),
                new PackingSlipLineDto(Guid.NewGuid(), _fx.Product1Id, null, "Product <b>", 2m)
            ],
            [new PackingSlipPackageDto(
                Guid.NewGuid(),
                "PKG<script>",
                2.5m,
                30m,
                20m,
                10m,
                DateTimeOffset.UtcNow,
                [
                    new PackingSlipPackageLineDto(Guid.NewGuid(), _fx.Product1Id, "PROD<1>", null, 5m),
                    new PackingSlipPackageLineDto(Guid.NewGuid(), _fx.Product1Id, null, "Product <b>", 2m)
                ])]);

        var html = PackingSlipRenderer.Render(dto);

        Assert.DoesNotContain("<script>", html);
        Assert.DoesNotContain("& Co.", html);
        Assert.DoesNotContain("<Main>", html);
        Assert.DoesNotContain("PROD<1>", html);
        Assert.DoesNotContain("Product <b>", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.Contains("&amp; Co.", html);
        Assert.Contains("&lt;Main&gt;", html);
        Assert.Contains("PROD&lt;1&gt;", html);
        Assert.Contains("Product &lt;b&gt;", html);
    }

    [Fact]
    public async Task FUL_022_Integration_PackingSlip_IsReadOnly()
    {
        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var (dispatchId, _, _, _) = await CreatePackedDispatchedAsync(scope, 5, null, "readonly");

        var query = scope.ServiceProvider.GetRequiredService<IDispatchQuery>();
        var dto = await query.GetPackingSlipAsync(dispatchId);
        Assert.NotNull(dto);
        Assert.Contains("Packing Slip", PackingSlipRenderer.Render(dto));

        await using var ful = new FulfillmentDbContext(_fx.FulfillmentOptions(), SystemBranchScope.Create());
        var dispatch = await ful.Dispatches.Include(d => d.Lines).SingleAsync(d => d.Id == dispatchId);
        var package = await ful.Packages.Include(p => p.Lines).SingleAsync(p => p.FulfillmentOrderId == dispatch.FulfillmentOrderId);

        Assert.Equal("Dispatched", dispatch.Status);
        Assert.Equal(5m, dispatch.Lines.Sum(l => l.Qty));
        Assert.Equal(5m, package.Lines.Sum(l => l.Qty));
    }
}