using Microsoft.EntityFrameworkCore;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Domain;
using SupplyForge.PlatformCore.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.PlatformCore.Infrastructure.Services;
using SupplyForge.Shared.Auditing;
using Xunit;

namespace SupplyForge.PlatformCore.IntegrationTests;

/// <summary>
/// PLT-041/PLT-045/PLT-076 (AUDIT-READ-1 inc. 1): branch-scoped audit
/// search over the real AuditLog table — filters, paging, fail-closed
/// scope, and PLT-044 read-side redaction. Rows are seeded directly with
/// a per-test unique actor id so tests stay independent inside the
/// class-shared throwaway database.
/// </summary>
public sealed class AuditQueryTests : IAsyncLifetime
{
    private string _dbName = string.Empty;

    public async Task InitializeAsync()
    {
        try
        {
            await InitializeCoreAsync();
        }
        catch
        {
            // xUnit does not call DisposeAsync when InitializeAsync throws:
            // drop the half-created throwaway database here instead.
            await ThrowawayDatabase.CleanupAfterFailedInitializeAsync(_dbName);
            throw;
        }
    }

    private async Task InitializeCoreAsync()
    {
        _dbName = ThrowawayDatabase.NewName("PlatAudit");
        await ThrowawayDatabase.CreateClonedAsync(_dbName);
    }

    public async Task DisposeAsync() => await ThrowawayDatabase.DropAsync(_dbName);

    private static AuditQueryService CreateService(
        PlatformCoreDbContext db, ICurrentBranchScope scope) =>
        new(db, scope, new BranchGuard(scope));

    private async Task SeedAsync(
        string actorId,
        string action,
        DateTimeOffset occurredAt,
        string? branchId = null,
        string actorType = "User",
        string entityType = "TestEntity",
        string? entityId = null,
        string? correlationId = null,
        string? detailsJson = null,
        Guid? id = null)
    {
        await using var db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        db.AuditLogs.Add(new AuditLog
        {
            Id = id ?? Guid.NewGuid(),
            OccurredAt = occurredAt,
            ActorType = actorType,
            ActorId = actorId,
            Action = action,
            EntityType = entityType,
            EntityId = entityId ?? $"entity-{actorId}",
            BranchId = branchId,
            DetailsJson = detailsJson,
            CorrelationId = correlationId,
        });
        await db.SaveChangesAsync();
    }

    private static string UniqueActor(string testName) => $"{testName}-{Guid.NewGuid():N}";

    [Fact]
    public async Task PLT_076_Paging_ReturnsRequestedPageWithTotalCount()
    {
        var actor = UniqueActor("paging");
        var now = DateTimeOffset.UtcNow;
        for (int i = 0; i < 5; i++)
        {
            await SeedAsync(actor, "plt076.paging", now.AddMinutes(-i));
        }

        await using var db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        var service = CreateService(db, SystemBranchScope.Create());

        var page = await service.SearchAsync(new AuditLogQuery(
            ActorId: actor, Page: 2, PageSize: 2));

        Assert.Equal(5, page.TotalCount);
        Assert.Equal(2, page.Page);
        Assert.Equal(2, page.PageSize);
        Assert.Equal(2, page.Items.Count);
        // Newest first: page 2 holds rows 3 and 4 by recency.
        Assert.True(page.Items[0].OccurredAt > page.Items[1].OccurredAt);
    }

    [Fact]
    public async Task PLT_076_PageSizeDefaultsAndClamps_AndInvalidPageThrows()
    {
        var actor = UniqueActor("pagesize");
        await SeedAsync(actor, "plt076.pagesize", DateTimeOffset.UtcNow);

        await using var db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        var service = CreateService(db, SystemBranchScope.Create());

        var oversized = await service.SearchAsync(new AuditLogQuery(
            ActorId: actor, PageSize: 5000));
        Assert.Equal(AuditLogQuery.MaxPageSizeValue, oversized.PageSize);

        var defaulted = await service.SearchAsync(new AuditLogQuery(
            ActorId: actor, PageSize: 0));
        Assert.Equal(AuditLogQuery.DefaultPageSizeValue, defaulted.PageSize);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            service.SearchAsync(new AuditLogQuery(ActorId: actor, Page: 0)));
    }

    [Fact]
    public async Task PLT_076_Ordering_IsDeterministicByTimeThenId()
    {
        var actor = UniqueActor("ordering");
        var sameInstant = DateTimeOffset.UtcNow;
        var ids = new List<Guid>();
        for (int i = 0; i < 4; i++)
        {
            var id = Guid.NewGuid();
            ids.Add(id);
            await SeedAsync(actor, "plt076.ordering", sameInstant, id: id);
        }

        await using var db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        var service = CreateService(db, SystemBranchScope.Create());

        var first = await service.SearchAsync(new AuditLogQuery(ActorId: actor));
        var second = await service.SearchAsync(new AuditLogQuery(ActorId: actor));

        Assert.Equal(
            first.Items.Select(item => item.Id),
            second.Items.Select(item => item.Id));
        // Same set of rows; the Id tie-break is SQL Server's
        // uniqueidentifier ordering, which differs from .NET Guid order —
        // the contract is determinism, not a client-side sort.
        Assert.Equal(
            ids.OrderBy(id => id),
            first.Items.Select(item => item.Id).OrderBy(id => id));
    }

    [Fact]
    public async Task PLT_041_Filter_ByActorEntityAndAction()
    {
        var actor = UniqueActor("filters");
        var now = DateTimeOffset.UtcNow;
        await SeedAsync(actor, "plt041.match", now, entityType: "Widget", entityId: "w-1");
        await SeedAsync(actor, "plt041.other", now, entityType: "Widget", entityId: "w-2");
        await SeedAsync(actor, "plt041.match", now, entityType: "Gadget", entityId: "g-1");

        await using var db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        var service = CreateService(db, SystemBranchScope.Create());

        var byAction = await service.SearchAsync(new AuditLogQuery(
            ActorId: actor, Action: "plt041.match"));
        Assert.Equal(2, byAction.TotalCount);

        var byEntity = await service.SearchAsync(new AuditLogQuery(
            ActorId: actor, EntityType: "Widget", EntityId: "w-1"));
        Assert.Equal(1, byEntity.TotalCount);
        Assert.Equal("plt041.match", byEntity.Items[0].Action);

        var byActorType = await service.SearchAsync(new AuditLogQuery(
            ActorId: actor, ActorType: "System"));
        Assert.Equal(0, byActorType.TotalCount);
    }

    [Fact]
    public async Task PLT_041_Filter_ByCorrelationIdAndDateRange()
    {
        var actor = UniqueActor("corr");
        var now = DateTimeOffset.UtcNow;
        await SeedAsync(actor, "plt041.corr", now.AddHours(-3), correlationId: "corr-A");
        await SeedAsync(actor, "plt041.corr", now.AddHours(-1), correlationId: "corr-B");
        await SeedAsync(actor, "plt041.corr", now, correlationId: "corr-B");

        await using var db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        var service = CreateService(db, SystemBranchScope.Create());

        var byCorrelation = await service.SearchAsync(new AuditLogQuery(
            ActorId: actor, CorrelationId: "corr-B"));
        Assert.Equal(2, byCorrelation.TotalCount);

        var inWindow = await service.SearchAsync(new AuditLogQuery(
            ActorId: actor, From: now.AddHours(-2), To: now.AddMinutes(1)));
        Assert.Equal(2, inWindow.TotalCount);
    }

    [Fact]
    public async Task PLT_045_BranchScopedCaller_SeesOnlyOwnBranchRows()
    {
        var actor = UniqueActor("branchscope");
        var branchA = Guid.NewGuid();
        var branchB = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await SeedAsync(actor, "plt045.rows", now, branchId: branchA.ToString());
        await SeedAsync(actor, "plt045.rows", now, branchId: branchB.ToString());
        await SeedAsync(actor, "plt045.rows", now, branchId: null);

        await using var db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        var service = CreateService(db, new RequestBranchScope([branchA], isCompanyWide: false));

        var page = await service.SearchAsync(new AuditLogQuery(ActorId: actor));

        // Foreign-branch and company-wide (null-branch) rows are invisible —
        // in items and in the total count (no existence leak, BRN-012).
        Assert.Equal(1, page.TotalCount);
        Assert.Equal(branchA.ToString(), page.Items[0].BranchId);
    }

    [Fact]
    public async Task PLT_045_CallerSuppliedForeignBranch_ThrowsNotFound()
    {
        var actor = UniqueActor("foreignbranch");
        var branchA = Guid.NewGuid();
        var branchB = Guid.NewGuid();
        await SeedAsync(actor, "plt045.foreign", DateTimeOffset.UtcNow, branchId: branchB.ToString());

        await using var db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        var service = CreateService(db, new RequestBranchScope([branchA], isCompanyWide: false));

        // BRN-012: outside-scope branch is reported as not found (404),
        // never disclosed as existing-but-forbidden.
        await Assert.ThrowsAsync<BranchNotFoundException>(() =>
            service.SearchAsync(new AuditLogQuery(ActorId: actor, BranchId: branchB)));
    }

    [Fact]
    public async Task PLT_045_NoBranchScope_FailsClosed()
    {
        var actor = UniqueActor("noscope");
        await SeedAsync(actor, "plt045.noscope", DateTimeOffset.UtcNow, branchId: Guid.NewGuid().ToString());

        await using var db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        var service = CreateService(db, NoBranchScope.Instance);

        var page = await service.SearchAsync(new AuditLogQuery(ActorId: actor));

        Assert.Equal(0, page.TotalCount);
        Assert.Empty(page.Items);
    }

    [Fact]
    public async Task PLT_045_CompanyWideScope_SeesAllBranches()
    {
        var actor = UniqueActor("companywide");
        var branchA = Guid.NewGuid();
        var branchB = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await SeedAsync(actor, "plt045.cw", now, branchId: branchA.ToString());
        await SeedAsync(actor, "plt045.cw", now, branchId: branchB.ToString());
        await SeedAsync(actor, "plt045.cw", now, branchId: null);

        await using var db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        var service = CreateService(db, new RequestBranchScope([], isCompanyWide: true));

        var page = await service.SearchAsync(new AuditLogQuery(ActorId: actor));

        Assert.Equal(3, page.TotalCount);
    }

    [Fact]
    public async Task PLT_044_Search_RedactsSensitiveDetailsOnRead()
    {
        var actor = UniqueActor("redaction");
        // Seeded directly, bypassing the writer, to prove read-side
        // redaction protects even legacy/unredacted rows (PLT-044).
        await SeedAsync(actor, "plt044.read", DateTimeOffset.UtcNow,
            detailsJson: "{\"password\":\"PlainPw!123\",\"note\":\"visible\"}");

        await using var db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        var service = CreateService(db, SystemBranchScope.Create());

        var page = await service.SearchAsync(new AuditLogQuery(ActorId: actor));

        var row = Assert.Single(page.Items);
        Assert.DoesNotContain("PlainPw!123", row.DetailsJson);
        Assert.Contains(SensitiveDataRedactor.RedactedValue, row.DetailsJson);
        Assert.Contains("visible", row.DetailsJson);
    }

    private sealed class FixedCorrelationIdProvider(string? correlationId) : ICorrelationIdProvider
    {
        public string? GetCorrelationId() => correlationId;
    }

    [Fact]
    public async Task PLT_040_Writer_StoresAmbientCorrelationId()
    {
        // AUDIT-READ-1 inc. 2: the writer stamps the ambient correlation id
        // (PLT-040) without any IAuditWriter signature change; the stored
        // row is then findable through the PLT-041 correlation filter.
        var actor = UniqueActor("writer-corr");
        var correlationId = $"corr-{Guid.NewGuid():N}";

        await using var db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        var writer = new PlatformSharedServices(
            db, TimeProvider.System, new FixedCorrelationIdProvider(correlationId));
        await writer.WriteAsync("User", actor, "plt040.writer", "TestEntity", "e-writer", null, null);

        var service = CreateService(db, SystemBranchScope.Create());
        var page = await service.SearchAsync(new AuditLogQuery(
            ActorId: actor, CorrelationId: correlationId));

        var row = Assert.Single(page.Items);
        Assert.Equal(correlationId, row.CorrelationId);
    }

    [Fact]
    public async Task PLT_040_Writer_WithoutProvider_StoresNullCorrelation()
    {
        // Existing construction pattern (no provider): behavior unchanged,
        // correlation stays null instead of throwing.
        var actor = UniqueActor("writer-nocorr");

        await using var db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        var writer = new PlatformSharedServices(db, TimeProvider.System);
        await writer.WriteAsync("User", actor, "plt040.writernull", "TestEntity", "e-writer", null, null);

        var row = await db.AuditLogs
            .AsNoTracking()
            .SingleAsync(a => a.ActorId == actor);
        Assert.Null(row.CorrelationId);
    }
}
