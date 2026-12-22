using Microsoft.EntityFrameworkCore;
using SupplyForge.Host.Data;
using SupplyForge.Integrations.Contracts.Outbox;
using SupplyForge.Integrations.Domain;
using SupplyForge.Integrations.Infrastructure.Data;
using SupplyForge.Integrations.Infrastructure.Outbox;

namespace SupplyForge.PlatformCore.IntegrationTests;

/// <summary>
/// NFR-023: GET /api/v1/outbox/dead-letter is offset-paged — 1-based page,
/// default size 20, max 100, deterministic order (OccurredAt desc, then Id),
/// stable across pages (no dup/gap), correct last/empty pages and pre-paging
/// total, and pending rows excluded from the total. Service-level against a
/// throwaway SQL Server (NFR-050); the HTTP envelope is proven by the updated
/// OutboxEndpointsTests and the PLT_071 bounded test.
/// </summary>
public class NFR_023_OutboxDeadLetterPagingTests : IAsyncLifetime
{
    private string _dbName = string.Empty;

    public async Task InitializeAsync()
    {
        try
        {
            _dbName = ThrowawayDatabase.NewName("PlatOutboxNfr023");
            await ThrowawayDatabase.CreateClonedAsync(_dbName);
        }
        catch
        {
            await ThrowawayDatabase.CleanupAfterFailedInitializeAsync(_dbName);
            throw;
        }
    }

    public async Task DisposeAsync() => await ThrowawayDatabase.DropAsync(_dbName);

    private const int SeededDead = 25;
    private const int SeededPending = 5;

    private async Task<(OutboxQuery Query, List<Guid> ExpectedOrdered)> SeedAsync(IntegrationsDbContext db)
    {
        var now = DateTimeOffset.UtcNow;
        var deadIds = new List<Guid>();
        var rows = new List<OutboxMessage>();

        // 25 dead-letter rows, newest first by insertion order (OccurredAt
        // distinct minutes, i=0 newest).
        for (var i = 0; i < SeededDead; i++)
        {
            var id = Guid.NewGuid();
            deadIds.Add(id);
            rows.Add(new OutboxMessage
            {
                Id = id,
                EventType = "dead.nfr023",
                Version = 1,
                PayloadJson = "{}",
                Status = "DeadLetter",
                OccurredAt = now.AddMinutes(-i),
                AttemptCount = 3,
                LastError = "simulated failure",
                BranchId = "BR-1",
            });
        }

        // 5 pending rows — excluded from the dead-letter total and pages.
        for (var i = 0; i < SeededPending; i++)
        {
            rows.Add(new OutboxMessage
            {
                Id = Guid.NewGuid(),
                EventType = "pending.nfr023",
                Version = 1,
                PayloadJson = "{}",
                Status = "Pending",
                OccurredAt = now.AddMinutes(-100 + i),
                AttemptCount = 0,
            });
        }

        await db.OutboxMessages.AddRangeAsync(rows);
        await db.SaveChangesAsync();

        // Ground truth: dead-letter rows newest first (OccurredAt desc; the
        // distinct minutes make the Id tie-breaker irrelevant here).
        var expected = deadIds;

        var query = new OutboxQuery(db);
        return (query, expected);
    }

    [Fact]
    public async Task NFR_023_Outbox_DefaultPage20_TotalAndPendingExcluded()
    {
        await using var db = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
        var (query, expected) = await SeedAsync(db);

        var page = await query.GetDeadLetterAsync(1, Paging.DefaultPageSize);

        Assert.Equal(Paging.DefaultPageSize, page.PageSize);
        Assert.Equal(SeededDead, page.TotalCount);
        Assert.Equal(Paging.DefaultPageSize, page.Items.Count);
        Assert.Equal(expected.Take(Paging.DefaultPageSize), page.Items.Select(i => i.Id));
        // Pending rows are not in the total.
        Assert.NotEqual(SeededDead + SeededPending, page.TotalCount);
    }

    [Fact]
    public async Task NFR_023_Outbox_Max100Allowed_101Rejected_AndInvalidPage()
    {
        await using var db = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
        var (query, _) = await SeedAsync(db);

        var maxPage = await query.GetDeadLetterAsync(1, Paging.MaxPageSize);
        Assert.Equal(Paging.MaxPageSize, maxPage.PageSize);
        Assert.Equal(SeededDead, maxPage.Items.Count);
        Assert.Equal(SeededDead, maxPage.TotalCount);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            async () => await query.GetDeadLetterAsync(1, Paging.MaxPageSize + 1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            async () => await query.GetDeadLetterAsync(0, 20));
    }

    [Fact]
    public async Task NFR_023_Outbox_StableAcrossPages_NoDupOrGap_LastAndEmpty()
    {
        await using var db = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
        var (query, expected) = await SeedAsync(db);
        var pageSize = 20;

        var collected = new List<Guid>();
        for (var page = 1; (page - 1) * pageSize < expected.Count; page++)
        {
            var p = await query.GetDeadLetterAsync(page, pageSize);
            collected.AddRange(p.Items.Select(i => i.Id));
            Assert.Equal(expected.Count, p.TotalCount);
        }

        Assert.Equal(expected, collected);

        var last = await query.GetDeadLetterAsync(2, pageSize);
        Assert.Equal(5, last.Items.Count);
        Assert.Equal(expected.Count, last.TotalCount);

        var beyond = await query.GetDeadLetterAsync(3, pageSize);
        Assert.Empty(beyond.Items);
        Assert.Equal(expected.Count, beyond.TotalCount);
    }
}