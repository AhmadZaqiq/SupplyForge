using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SupplyForge.Fulfillment;
using SupplyForge.Fulfillment.Contracts;
using SupplyForge.Fulfillment.Infrastructure;
using SupplyForge.Fulfillment.Infrastructure.Data;
using SupplyForge.Inventory.Domain;
using SupplyForge.Inventory.Infrastructure.Data;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Sales.Infrastructure.Data;

namespace SupplyForge.Fulfillment.IntegrationTests;

/// <summary>
/// FUL-034 dispatch note: HTML/print output generated from existing dispatch
/// records. Read-only, branch-scoped, HTML-encoded. Requirement IDs in test
/// names (NFR-051). Service-level on real SQL Server throwaway databases.
/// </summary>
public sealed class FUL_034_DispatchNoteIntegrationTests : IAsyncLifetime
{
    private readonly FulfillmentTestFixture _fx = new();

    public Task InitializeAsync() => _fx.InitializeAsync();

    public Task DisposeAsync() => _fx.DisposeAsync();

    private async Task<(Guid DispatchId, Guid SalesOrderId, Guid FulfillmentOrderId)> CreateDispatchedAsync(
        IServiceScope scope,
        int qty,
        string keyPrefix)
    {
        var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();
        var query = scope.ServiceProvider.GetRequiredService<IFulfillmentQuery>();

        var soId = await _fx.SeedConfirmedOrderAsync(
            [(_fx.Product1Id, _fx.Warehouse1Id, _fx.LocationA1Id, qty)]);
        await _fx.SeedBalanceAsync(_fx.Product1Id, _fx.Warehouse1Id, _fx.LocationA1Id, 10m, qty);

        var orderId = (await service.CreateFromSalesOrderAsync(soId, $"{keyPrefix}-create")).Single();
        await service.ClaimAsync(orderId, $"{keyPrefix}-claim");
        var lineId = (await query.GetOrderAsync(orderId))!.Lines.Single().Id;
        await service.ConfirmPickAsync(orderId, lineId, qty, null, $"{keyPrefix}-pick");
        await service.CreatePackageAsync(orderId,
            [new FulfillmentService.PackageLineInput((await query.GetOrderAsync(orderId))!.Lines.Single().SalesOrderLineId, qty)],
            $"{keyPrefix}-pack");
        var dispatchId = await service.DispatchAsync(orderId, null, $"{keyPrefix}-disp");

        return (dispatchId, soId, orderId);
    }

    [Fact]
    public async Task FUL_034_Integration_DispatchNote_ReturnsHtml()
    {
        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var (dispatchId, _, _) = await CreateDispatchedAsync(scope, 5, "html");

        var dispatchQuery = scope.ServiceProvider.GetRequiredService<IDispatchQuery>();
        var dto = await dispatchQuery.GetDispatchAsync(dispatchId);

        Assert.NotNull(dto);
        Assert.Equal(dispatchId, dto.DispatchId);
        Assert.Equal("Dispatched", dto.Status);
        Assert.False(string.IsNullOrWhiteSpace(dto.DispatchNumber));

        var html = DispatchNoteRenderer.Render(dto);
        Assert.False(string.IsNullOrWhiteSpace(html));
        Assert.Contains("<!DOCTYPE html>", html);
        Assert.Contains("Dispatch Note", html);
        Assert.Contains(dto.DispatchNumber, html);
    }

    [Fact]
    public async Task FUL_034_Integration_DispatchNote_ContainsDispatchedLines()
    {
        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var (dispatchId, _, _) = await CreateDispatchedAsync(scope, 5, "lines");

        var dispatchQuery = scope.ServiceProvider.GetRequiredService<IDispatchQuery>();
        var dto = await dispatchQuery.GetDispatchAsync(dispatchId);

        Assert.NotNull(dto);
        Assert.Single(dto.Lines);
        Assert.Equal(5m, dto.Lines[0].Qty);
        Assert.Equal(_fx.Product1Id, dto.Lines[0].ProductId);

        var html = DispatchNoteRenderer.Render(dto);
        Assert.Contains("5", html); // dispatched quantity appears in HTML
    }

    [Fact]
    public async Task FUL_034_Integration_DispatchNote_PartialDispatch()
    {
        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();
        var query = scope.ServiceProvider.GetRequiredService<IFulfillmentQuery>();

        var soId = await _fx.SeedConfirmedOrderAsync(
            [(_fx.Product1Id, _fx.Warehouse1Id, _fx.LocationA1Id, 10m)]);
        await _fx.SeedBalanceAsync(_fx.Product1Id, _fx.Warehouse1Id, _fx.LocationA1Id, 10m, 10m);

        var orderId = (await service.CreateFromSalesOrderAsync(soId, "partial-disp-create")).Single();
        await service.ClaimAsync(orderId, "partial-disp-claim");
        var lineId = (await query.GetOrderAsync(orderId))!.Lines.Single().Id;
        await service.ConfirmPickAsync(orderId, lineId, 10m, null, "partial-disp-pick");
        await service.CreatePackageAsync(orderId,
            [new FulfillmentService.PackageLineInput((await query.GetOrderAsync(orderId))!.Lines.Single().SalesOrderLineId, 10m)],
            "partial-disp-pack");

        // Dispatch only 3 of 10 picked units (partial dispatch, FUL-033).
        var soLineId = (await query.GetOrderAsync(orderId))!.Lines.Single().SalesOrderLineId;
        var dispatchId = await service.DispatchAsync(orderId,
            [new FulfillmentService.DispatchLineInput(soLineId, 3m)], "partial-disp-1");

        var dispatchQuery = scope.ServiceProvider.GetRequiredService<IDispatchQuery>();
        var dto = await dispatchQuery.GetDispatchAsync(dispatchId);

        Assert.NotNull(dto);
        Assert.Single(dto.Lines);
        Assert.Equal(3m, dto.Lines[0].Qty); // only dispatched qty, not the full 10

        var html = DispatchNoteRenderer.Render(dto);
        // Dispatched quantity (3) appears in the qty cell; CSS "10pt" is not a quantity.
        Assert.Contains("<td class=\"qty\">3</td>", html);
        Assert.DoesNotContain("<td class=\"qty\">10</td>", html);
    }

    [Fact]
    public async Task FUL_034_Integration_DispatchNote_RespectsBranchScope()
    {
        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var (dispatchId, _, _) = await CreateDispatchedAsync(scope, 5, "branch");

        // Different branch scope: dispatch must be invisible (fail-closed).
        using var otherScope = _fx.CreateScope(_fx.BranchScope(Guid.NewGuid()));
        var dispatchQuery = otherScope.ServiceProvider.GetRequiredService<IDispatchQuery>();
        var dto = await dispatchQuery.GetDispatchAsync(dispatchId);

        Assert.Null(dto);
    }

    [Fact]
    public async Task FUL_034_Integration_DispatchNote_EncodesDynamicHtmlValues()
    {
        // The renderer HTML-encodes all dynamic values. Verify with a DTO
        // containing characters that must be escaped.
        var dto = new DispatchNoteDto(
            Guid.NewGuid(),
            "DISP-123",
            DateTimeOffset.UtcNow,
            "Dispatched",
            _fx.CustomerId,
            "CUST<script>",
            null,
            Guid.NewGuid(),
            "SO-999",
            _fx.Warehouse1Id,
            "WH-1",
            "Warehouse <Main>",
            Guid.NewGuid(),
            "CARR",
            "Carrier & Co.",
            "TRACK-1",
            _fx.UserId,
            [
                new DispatchNoteLineDto(
                    Guid.NewGuid(),
                    _fx.Product1Id,
                    "PROD<1>",
                    null,
                    5m)
            ]);

        var html = DispatchNoteRenderer.Render(dto);

        // Special characters must be encoded, never raw.
        Assert.DoesNotContain("<script>", html);
        Assert.DoesNotContain("& Co.", html);
        Assert.DoesNotContain("<Main>", html);
        Assert.DoesNotContain("PROD<1>", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.Contains("&amp; Co.", html);
        Assert.Contains("&lt;Main&gt;", html);
        Assert.Contains("PROD&lt;1&gt;", html);
    }

    [Fact]
    public async Task FUL_034_Integration_DispatchNote_IsReadOnly()
    {
        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var (dispatchId, _, _) = await CreateDispatchedAsync(scope, 5, "readonly");

        var dispatchQuery = scope.ServiceProvider.GetRequiredService<IDispatchQuery>();

        // Capture state before rendering.
        await using (var ful = new FulfillmentDbContext(_fx.FulfillmentOptions(), SystemBranchScope.Create()))
        {
            var before = await ful.Dispatches
                .Include(d => d.Lines)
                .SingleAsync(d => d.Id == dispatchId);
            var beforeQty = before.Lines.Sum(l => l.Qty);
            var beforeStatus = before.Status;

            // Render the dispatch note multiple times.
            var dto1 = await dispatchQuery.GetDispatchAsync(dispatchId);
            var html1 = DispatchNoteRenderer.Render(dto1!);
            var dto2 = await dispatchQuery.GetDispatchAsync(dispatchId);
            var html2 = DispatchNoteRenderer.Render(dto2!);

            // Rendering produces identical output (deterministic, read-only).
            Assert.Equal(html1, html2);

            // No database mutations: dispatch row unchanged.
            var after = await ful.Dispatches
                .Include(d => d.Lines)
                .SingleAsync(d => d.Id == dispatchId);
            Assert.Equal(beforeQty, after.Lines.Sum(l => l.Qty));
            Assert.Equal(beforeStatus, after.Status);
            Assert.Equal(before.DispatchedAt, after.DispatchedAt);
        }
    }

    [Fact]
    public async Task FUL_034_Integration_DispatchNote_UnknownDispatch_ReturnsNull()
    {
        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var dispatchQuery = scope.ServiceProvider.GetRequiredService<IDispatchQuery>();

        var dto = await dispatchQuery.GetDispatchAsync(Guid.NewGuid());
        Assert.Null(dto);
    }
}
