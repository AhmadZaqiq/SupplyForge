using Microsoft.EntityFrameworkCore;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Shipping.Domain;
using SupplyForge.Shipping.Infrastructure;
using SupplyForge.Shipping.Infrastructure.Data;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;

namespace SupplyForge.Shipping.UnitTests;

/// <summary>
/// Unit tests for the A4 carrier master (SHP-001). Carriers are company-wide;
/// create/update require the <c>shipping.carrier.manage</c> permission, the code
/// is unique and immutable, and commands are idempotent (IDEM-01…05).
/// </summary>
public sealed class CarrierServiceTests
{
    private static (CarrierService Service, ShippingDbContext Db) Build(bool grant = true)
    {
        var db = new ShippingDbContext(
            new DbContextOptionsBuilder<ShippingDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options,
            BranchScopeDefaults.NoScope);
        var service = new CarrierService(
            db,
            new FakeCurrentUser(Guid.NewGuid()),
            new FakePermissionResolver(grant),
            new FakeIdempotencyStore(),
            new FakeAuditWriter(),
            new FakeSessionFactory());
        return (service, db);
    }

    private static CreateCarrierCommand NewCommand(string code = "DHL") =>
        new("DHL Express", code, "Standard,Express", "Jane", "+1-555", "jane@dhl.example",
            "https://dhl.example/track?={tracking}");

    [Fact]
    public async Task SHP_001_Create_PersistsActiveManualCarrier()
    {
        var (service, db) = Build();
        Guid id = await service.CreateAsync(NewCommand(), "key-1");

        var carrier = await db.Carriers.SingleAsync(c => c.Id == id);
        Assert.Equal("DHL Express", carrier.Name);
        Assert.Equal("DHL", carrier.Code);
        Assert.True(carrier.IsActive);
        Assert.Equal(CarrierIntegrationType.Manual, carrier.IntegrationType);
    }

    [Fact]
    public async Task SHP_001_Create_RejectsMissingName()
    {
        var (service, _) = Build();
        var command = NewCommand() with { Name = "  " };
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateAsync(command, "key-1"));
    }

    [Fact]
    public async Task SHP_001_Create_RejectsMissingCode()
    {
        var (service, _) = Build();
        var command = NewCommand() with { Code = "" };
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateAsync(command, "key-1"));
    }

    [Fact]
    public async Task SHP_001_Create_RejectsDuplicateCode()
    {
        var (service, _) = Build();
        await service.CreateAsync(NewCommand("UPS"), "key-1");
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CreateAsync(NewCommand("UPS"), "key-2"));
    }

    [Fact]
    public async Task SHP_001_Create_RequiresManagePermission()
    {
        var (service, _) = Build(grant: false);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CreateAsync(NewCommand(), "key-1"));
    }

    [Fact]
    public async Task SHP_001_Create_IsIdempotentReplayReturnsSameId()
    {
        var (service, db) = Build();
        Guid first = await service.CreateAsync(NewCommand(), "key-1");
        Guid second = await service.CreateAsync(NewCommand(), "key-1");

        Assert.Equal(first, second);
        Assert.Equal(1, await db.Carriers.CountAsync());
    }

    [Fact]
    public async Task SHP_001_Create_ReplayWithDifferentPayloadRejected()
    {
        var (service, _) = Build();
        await service.CreateAsync(NewCommand("DHL"), "key-1");
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CreateAsync(NewCommand("FEDEX"), "key-1"));
    }

    [Fact]
    public async Task SHP_001_Update_ChangesEditableFields()
    {
        var (service, db) = Build();
        Guid id = await service.CreateAsync(NewCommand("DHL"), "key-1");

        await service.UpdateAsync(
            id,
            new UpdateCarrierCommand("DHL Global", "Express", null, null, null, null, false),
            "key-2");

        var carrier = await db.Carriers.SingleAsync(c => c.Id == id);
        Assert.Equal("DHL Global", carrier.Name);
        Assert.Equal("Express", carrier.ServiceLevels);
        Assert.False(carrier.IsActive);
    }

    [Fact]
    public async Task SHP_001_Update_CodeIsImmutable()
    {
        var (service, db) = Build();
        Guid id = await service.CreateAsync(NewCommand("DHL"), "key-1");

        await service.UpdateAsync(
            id, new UpdateCarrierCommand("DHL Global", null, null, null, null, null, true), "key-2");

        var carrier = await db.Carriers.SingleAsync(c => c.Id == id);
        Assert.Equal("DHL", carrier.Code);
    }

    [Fact]
    public async Task SHP_001_Update_NotFoundRejected()
    {
        var (service, _) = Build();
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.UpdateAsync(
                Guid.NewGuid(),
                new UpdateCarrierCommand("X", null, null, null, null, null, true),
                "key-1"));
    }

    [Fact]
    public async Task SHP_001_Update_IsIdempotentReplay()
    {
        var (service, db) = Build();
        Guid id = await service.CreateAsync(NewCommand("DHL"), "key-1");

        await service.UpdateAsync(
            id, new UpdateCarrierCommand("DHL Global", null, null, null, null, null, false), "key-2");
        await service.UpdateAsync(
            id, new UpdateCarrierCommand("DHL Global", null, null, null, null, null, false), "key-2");

        var carrier = await db.Carriers.SingleAsync(c => c.Id == id);
        Assert.Equal("DHL Global", carrier.Name);
    }

    private sealed class FakeCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserId { get; } = userId;
        public bool IsAuthenticated => true;
    }

    private sealed class FakePermissionResolver(bool grant) : IPermissionResolver
    {
        public Task<bool> HasPermissionAsync(
            Guid userId, string permissionCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(grant);
    }

    private sealed class FakeAuditWriter : IAuditWriter
    {
        public Task WriteAsync(string actorType, string? actorId, string action, string? entityType,
            string? entityId, string? branchId, string? detailsJson, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private sealed class FakeSessionFactory : IDbSessionFactory
    {
        public Task<IDbSession> BeginAsync(CancellationToken ct = default) =>
            Task.FromResult<IDbSession>(new FakeSession());
    }

    private sealed class FakeSession : IDbSession
    {
        public bool IsCompleted { get; private set; }
        public Task CommitAsync(CancellationToken ct = default)
        {
            IsCompleted = true;
            return Task.CompletedTask;
        }
        public Task RollbackAsync(CancellationToken ct = default)
        {
            IsCompleted = true;
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeIdempotencyStore : IIdempotencyStore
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