using Microsoft.EntityFrameworkCore;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Shipping.Domain;
using SupplyForge.Shipping.Infrastructure;
using SupplyForge.Shipping.Infrastructure.Data;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;

namespace SupplyForge.Shipping.IntegrationTests;

/// <summary>
/// Integration tests for the A4 carrier master (SHP-001) on real SQL Server
/// throwaway databases. Verifies persistence, the unique carrier-code index,
/// update, query and idempotent replay. Requirement IDs are in every test name
/// (NFR-051).
/// </summary>
public sealed class CarrierIntegrationTests : IAsyncLifetime
{
    private readonly string _dbName;
    private ShippingDbContext _db = null!;

    public CarrierIntegrationTests()
    {
        _dbName = ThrowawayDatabase.NewName("Shipping");
    }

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
        await ThrowawayDatabase.CreateAsync(_dbName);
        _db = new ShippingDbContext(ThrowawayDatabase.Shipping(_dbName), BranchScopeDefaults.NoScope);
        await _db.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        if (_db != null)
        {
            await _db.DisposeAsync();
        }
        await ThrowawayDatabase.DropAsync(_dbName);
    }

    private CarrierService BuildService(bool grant = true) =>
        new(
            _db,
            new IntegrationFakeCurrentUser(Guid.NewGuid()),
            new IntegrationFakePermissionResolver(grant),
            new IntegrationFakeIdempotencyStore(),
            new IntegrationFakeAuditWriter(),
            new IntegrationFakeSessionFactory());

    private static CreateCarrierCommand NewCommand(string code = "DHL") =>
        new("DHL Express", code, "Standard,Express", "Jane", "+1-555", "jane@dhl.example",
            "https://dhl.example/track?={tracking}");

    [Fact]
    public async Task SHP_001_Integration_Create_PersistsActiveManualCarrier()
    {
        var service = BuildService();
        Guid id = await service.CreateAsync(NewCommand(), "key-1");

        var carrier = await _db.Carriers.SingleAsync(c => c.Id == id);
        Assert.Equal("DHL Express", carrier.Name);
        Assert.Equal("DHL", carrier.Code);
        Assert.True(carrier.IsActive);
        Assert.Equal(CarrierIntegrationType.Manual, carrier.IntegrationType);
    }

    [Fact]
    public async Task SHP_001_Integration_DuplicateCode_RejectedByUniqueIndex()
    {
        // Bypass the service's friendly pre-check and insert two carriers with the
        // same code directly: the unique IX_Carrier_Code index must reject the
        // second at the database level (SHP-001).
        _db.Carriers.Add(new Carrier { Id = Guid.NewGuid(), Name = "A", Code = "UPS", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
        await _db.SaveChangesAsync();

        _db.Carriers.Add(new Carrier { Id = Guid.NewGuid(), Name = "B", Code = "UPS", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
        await Assert.ThrowsAsync<DbUpdateException>(() => _db.SaveChangesAsync());
    }

    [Fact]
    public async Task SHP_001_Integration_Update_PersistsChangesAndKeepsCode()
    {
        var service = BuildService();
        Guid id = await service.CreateAsync(NewCommand("DHL"), "key-1");

        await service.UpdateAsync(
            id, new UpdateCarrierCommand("DHL Global", "Express", null, null, null, null, false), "key-2");

        var carrier = await _db.Carriers.SingleAsync(c => c.Id == id);
        Assert.Equal("DHL Global", carrier.Name);
        Assert.Equal("DHL", carrier.Code);
        Assert.False(carrier.IsActive);
    }

    [Fact]
    public async Task SHP_001_Integration_Query_ReturnsCarrierAndActiveByCode()
    {
        var service = BuildService();
        Guid id = await service.CreateAsync(NewCommand("DHL"), "key-1");
        var query = new CarrierQueryService(_db);

        var byId = await query.GetCarrierAsync(id);
        Assert.NotNull(byId);
        Assert.Equal("DHL", byId!.Code);

        var byCode = await query.GetActiveCarrierByCodeAsync("DHL");
        Assert.NotNull(byCode);
        Assert.Equal(id, byCode!.Id);

        var missing = await query.GetActiveCarrierByCodeAsync("NOPE");
        Assert.Null(missing);
    }

    [Fact]
    public async Task SHP_001_Integration_IdempotentReplay_ExactlyOneRow()
    {
        var service = BuildService();
        Guid first = await service.CreateAsync(NewCommand("DHL"), "key-1");
        Guid second = await service.CreateAsync(NewCommand("DHL"), "key-1");

        Assert.Equal(first, second);
        Assert.Equal(1, await _db.Carriers.CountAsync(c => c.Code == "DHL"));
    }

    private sealed class IntegrationFakeCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserId { get; } = userId;
        public bool IsAuthenticated => true;
    }

    private sealed class IntegrationFakePermissionResolver(bool grant) : IPermissionResolver
    {
        public Task<bool> HasPermissionAsync(
            Guid userId, string permissionCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(grant);
    }

    private sealed class IntegrationFakeAuditWriter : IAuditWriter
    {
        public Task WriteAsync(string actorType, string? actorId, string action, string? entityType,
            string? entityId, string? branchId, string? detailsJson, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private sealed class IntegrationFakeSessionFactory : IDbSessionFactory
    {
        public Task<IDbSession> BeginAsync(CancellationToken ct = default) =>
            Task.FromResult<IDbSession>(new IntegrationFakeSession());

        private sealed class IntegrationFakeSession : IDbSession
        {
            public bool IsCompleted => false;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            public Task CommitAsync(CancellationToken ct = default) => Task.CompletedTask;
            public Task RollbackAsync(CancellationToken ct = default) => Task.CompletedTask;
        }
    }

    private sealed class IntegrationFakeIdempotencyStore : IIdempotencyStore
    {
        private readonly Dictionary<string, (string Hash, bool Completed)> _store = new();

        public Task<IdempotencyClaimResult> TryClaimAsync(
            string key, string hash, CancellationToken ct = default)
        {
            if (_store.TryGetValue(key, out var e))
            {
                if (e.Completed && e.Hash == hash)
                {
                    return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.AlreadyCompleted));
                }
                if (e.Hash != hash)
                {
                    return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.PayloadMismatch));
                }
                return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.InProgress));
            }
            _store[key] = (hash, false);
            return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.Claimed));
        }

        public Task CompleteAsync(string key, string? snapshot, CancellationToken ct = default)
        {
            if (_store.ContainsKey(key))
            {
                _store[key] = (_store[key].Hash, true);
            }
            return Task.CompletedTask;
        }

        public Task ReleaseAsync(string key, CancellationToken ct = default)
        {
            _store.Remove(key);
            return Task.CompletedTask;
        }
    }
}