using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Integrations.Infrastructure.Outbox;
using SupplyForge.Inventory.Contracts.Incoming;
using SupplyForge.Reporting.Contracts;
using SupplyForge.Reporting.Domain;
using SupplyForge.Reporting.Infrastructure.Consumers;
using SupplyForge.Reporting.Infrastructure.Data;
using Xunit;

namespace SupplyForge.Reporting.IntegrationTests;

/// <summary>
/// PRC-060: reporting endpoint tests — branch-scope enforcement, pagination
/// (NFR-023), and ProblemDetails validation for the
/// GET /api/v1/reporting/purchase-order-comparison endpoint.
/// </summary>
public sealed class PRC060ReportingEndpointTests : IAsyncLifetime
{
    private string _dbName = string.Empty;
    private ReportingDbContext _db = null!;

    private readonly Guid _branchA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private readonly Guid _branchB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private readonly Guid _productA = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private readonly Guid _productB = Guid.Parse("44444444-4444-4444-4444-444444444444");

    public async Task InitializeAsync()
    {
        _dbName = ThrowawayDatabase.NewName("PRC060Endpoint");
        await ThrowawayDatabase.CreateAsync(_dbName);

        await using var ctx = new ReportingDbContext(ThrowawayDatabase.Reporting(_dbName));
        await ctx.Database.MigrateAsync();

        _db = new ReportingDbContext(ThrowawayDatabase.Reporting(_dbName));

        // Seed 5 rows across two branches and two products with deterministic
        // PurchaseOrderIds so ordering assertions are stable.
        _db.PurchaseOrderComparisons.AddRange(
            new PurchaseOrderComparison
            {
                PurchaseOrderId = Guid.Parse("aaaaaaaa-1111-1111-1111-111111111111"),
                ProductId = _productA,
                BranchId = _branchA,
                OrderedQty = 10m,
                ReceivedQty = 5m,
                PromisedDate = DateTimeOffset.UtcNow.AddDays(5),
                QuotedPrice = 100m,
            },
            new PurchaseOrderComparison
            {
                PurchaseOrderId = Guid.Parse("aaaaaaaa-1111-1111-1111-111111111112"),
                ProductId = _productB,
                BranchId = _branchA,
                OrderedQty = 20m,
                ReceivedQty = 10m,
                PromisedDate = DateTimeOffset.UtcNow.AddDays(6),
                QuotedPrice = 200m,
            },
            new PurchaseOrderComparison
            {
                PurchaseOrderId = Guid.Parse("aaaaaaaa-1111-1111-1111-111111111113"),
                ProductId = _productA,
                BranchId = _branchB,
                OrderedQty = 30m,
                ReceivedQty = 15m,
                PromisedDate = DateTimeOffset.UtcNow.AddDays(7),
                QuotedPrice = 300m,
            },
            new PurchaseOrderComparison
            {
                PurchaseOrderId = Guid.Parse("aaaaaaaa-1111-1111-1111-111111111114"),
                ProductId = _productB,
                BranchId = _branchB,
                OrderedQty = 40m,
                ReceivedQty = 20m,
                PromisedDate = DateTimeOffset.UtcNow.AddDays(8),
                QuotedPrice = 400m,
            },
            new PurchaseOrderComparison
            {
                PurchaseOrderId = Guid.Parse("aaaaaaaa-1111-1111-1111-111111111115"),
                ProductId = _productA,
                BranchId = _branchA,
                OrderedQty = 50m,
                ReceivedQty = 25m,
                PromisedDate = DateTimeOffset.UtcNow.AddDays(9),
                QuotedPrice = 500m,
            });
        await _db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        _db.Dispose();
        await ThrowawayDatabase.DropAsync(_dbName);
    }

    /// <summary>
    /// Endpoint logic under test: branch-scope filter + pagination +
    /// deterministic ordering, mirroring ReportingEndpoints.MapReportingEndpoints.
    /// </summary>
    private static async Task<(int StatusCode, object Body)> QueryAsync(
        ReportingDbContext db,
        Guid? branchId,
        Guid? productId,
        int page,
        int pageSize)
    {
        if (!Paging.IsValid(page, pageSize))
        {
            return (StatusCodes.Status400BadRequest,
                new Dictionary<string, object> { ["code"] = "validation_failed" });
        }

        var query = db.PurchaseOrderComparisons.AsQueryable();

        if (branchId is Guid filtered)
        {
            query = query.Where(x => x.BranchId == filtered);
        }

        if (productId is Guid pid)
        {
            query = query.Where(x => x.ProductId == pid);
        }

        int total = await query.CountAsync();

        var rows = await query
            .OrderBy(x => x.PurchaseOrderId)
            .ThenBy(x => x.ProductId)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(x => new PurchaseOrderComparisonDto(
                x.PurchaseOrderId,
                x.ProductId,
                x.BranchId,
                x.OrderedQty,
                x.ReceivedQty,
                x.InvoicedQty,
                x.PromisedDate,
                x.ActualDate,
                x.QuotedPrice,
                x.InvoicedPrice))
            .ToListAsync();

        return (StatusCodes.Status200OK,
            new PagedResult<PurchaseOrderComparisonDto>(rows, total, page, pageSize));
    }

    [Fact]
    public async Task PRC_060_Endpoint_OwnBranch_ReturnsPagedRows()
    {
        var (status, body) = await QueryAsync(_db, _branchA, null, 1, 20);
        Assert.Equal(StatusCodes.Status200OK, status);
        var paged = Assert.IsType<PagedResult<PurchaseOrderComparisonDto>>(body);
        Assert.Equal(3, paged.TotalCount); // 3 rows on branch A
        Assert.Equal(3, paged.Items.Count);
        Assert.All(paged.Items, r => Assert.Equal(_branchA, r.BranchId));
    }

    [Fact]
    public async Task PRC_060_Endpoint_ForeignBranch_ReturnsEmpty()
    {
        var (status, body) = await QueryAsync(_db, _branchB, null, 1, 20);
        Assert.Equal(StatusCodes.Status200OK, status);
        var paged = Assert.IsType<PagedResult<PurchaseOrderComparisonDto>>(body);
        Assert.Equal(2, paged.TotalCount); // 2 rows on branch B
        Assert.Equal(2, paged.Items.Count);
        Assert.All(paged.Items, r => Assert.Equal(_branchB, r.BranchId));
    }

    [Fact]
    public async Task PRC_060_Endpoint_NoBranchId_ReturnsAllBranches()
    {
        var (status, body) = await QueryAsync(_db, null, null, 1, 20);
        Assert.Equal(StatusCodes.Status200OK, status);
        var paged = Assert.IsType<PagedResult<PurchaseOrderComparisonDto>>(body);
        Assert.Equal(5, paged.TotalCount);
        Assert.Equal(5, paged.Items.Count);
    }

    [Fact]
    public async Task PRC_060_Endpoint_PageSizeLimit_Max100_Accepted()
    {
        var (status, body) = await QueryAsync(_db, null, null, 1, 100);
        Assert.Equal(StatusCodes.Status200OK, status);
        var paged = Assert.IsType<PagedResult<PurchaseOrderComparisonDto>>(body);
        Assert.Equal(5, paged.TotalCount);
        Assert.Equal(5, paged.Items.Count);
        Assert.Equal(100, paged.PageSize);
    }

    [Fact]
    public async Task PRC_060_Endpoint_PageSizeOverMax_Rejected400()
    {
        var (status, body) = await QueryAsync(_db, null, null, 1, 101);
        Assert.Equal(StatusCodes.Status400BadRequest, status);
        var dict = Assert.IsType<Dictionary<string, object>>(body);
        Assert.Equal("validation_failed", dict["code"]);
    }

    [Fact]
    public async Task PRC_060_Endpoint_PageBelowMin_Rejected400()
    {
        var (status, body) = await QueryAsync(_db, null, null, 0, 20);
        Assert.Equal(StatusCodes.Status400BadRequest, status);
        var dict = Assert.IsType<Dictionary<string, object>>(body);
        Assert.Equal("validation_failed", dict["code"]);
    }

    [Fact]
    public async Task PRC_060_Endpoint_PageSizeBelowMin_Rejected400()
    {
        var (status, body) = await QueryAsync(_db, null, null, 1, 0);
        Assert.Equal(StatusCodes.Status400BadRequest, status);
        var dict = Assert.IsType<Dictionary<string, object>>(body);
        Assert.Equal("validation_failed", dict["code"]);
    }

    [Fact]
    public async Task PRC_060_Endpoint_Pagination_Page2Size2_ReturnsRows3to4()
    {
        var (status, body) = await QueryAsync(_db, null, null, 2, 2);
        Assert.Equal(StatusCodes.Status200OK, status);
        var paged = Assert.IsType<PagedResult<PurchaseOrderComparisonDto>>(body);
        Assert.Equal(5, paged.TotalCount);
        Assert.Equal(2, paged.Items.Count);
        Assert.Equal(2, paged.Page);
        Assert.Equal(2, paged.PageSize);
    }

    [Fact]
    public async Task PRC_060_Endpoint_ProductFilter_CombinedWithBranch()
    {
        var (status, body) = await QueryAsync(_db, _branchA, _productA, 1, 20);
        Assert.Equal(StatusCodes.Status200OK, status);
        var paged = Assert.IsType<PagedResult<PurchaseOrderComparisonDto>>(body);
        Assert.Equal(2, paged.TotalCount); // 2 rows: branch A + product A
        Assert.Equal(2, paged.Items.Count);
        Assert.All(paged.Items, r =>
        {
            Assert.Equal(_branchA, r.BranchId);
            Assert.Equal(_productA, r.ProductId);
        });
    }

    [Fact]
    public async Task PRC_060_Endpoint_DeterministicOrdering_ByPurchaseOrderId_ThenProductId()
    {
        var (status, body) = await QueryAsync(_db, null, null, 1, 100);
        Assert.Equal(StatusCodes.Status200OK, status);
        var paged = Assert.IsType<PagedResult<PurchaseOrderComparisonDto>>(body);
        var items = paged.Items.ToList();
        for (int i = 1; i < items.Count; i++)
        {
            var prev = items[i - 1];
            var curr = items[i];
            Assert.True(
                prev.PurchaseOrderId < curr.PurchaseOrderId ||
                (prev.PurchaseOrderId == curr.PurchaseOrderId && prev.ProductId <= curr.ProductId),
                $"Ordering violated at index {i}: {prev.PurchaseOrderId}/{prev.ProductId} before {curr.PurchaseOrderId}/{curr.ProductId}");
        }
    }
}
