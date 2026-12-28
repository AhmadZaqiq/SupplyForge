using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SupplyForge.Host.Data;
using SupplyForge.Integrations.Infrastructure.Data;
using SupplyForge.Integrations.Infrastructure.Outbox;
using SupplyForge.MasterData.Domain;
using SupplyForge.MasterData.Infrastructure.Data;
using SupplyForge.MasterData.Infrastructure.Warehouse;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Application.Security;
using SupplyForge.PlatformCore.Infrastructure.Application.Auth;
using SupplyForge.PlatformCore.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.PlatformCore.Infrastructure.Services;
using SupplyForge.Procurement.Infrastructure;
using SupplyForge.Procurement.Infrastructure.Data;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Outbox;
using SupplyForge.Shared.Sequencing;
using Xunit;

namespace SupplyForge.Procurement.IntegrationTests;

/// <summary>
/// Integration tests for the Purchase Requisition command service (A2-1b).
/// Tests run against throwaway SQL Server databases with real EF Core
/// migrations and the real shared services (idempotency, outbox, document
/// numbering, audit, branch guard). Requirement IDs are included in every test
/// name (NFR-051).
/// </summary>
public sealed class RequisitionOrchestrationTests : IAsyncLifetime
{
    private string _dbName = string.Empty;
    private IServiceProvider _services = null!;

    private Guid _productId;
    private Guid _warehouse1Id;
    private Guid _warehouse3Id;
    private Guid _branch1Id;
    private Guid _branch3Id;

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
        _dbName = ThrowawayDatabase.NewName("ProcReq");
        await ThrowawayDatabase.CreateAsync(_dbName);

        await using (var md = new MasterDataDbContext(ThrowawayDatabase.MasterData(_dbName), SystemBranchScope.Create()))
        {
            await md.Database.MigrateAsync();
        }
        await using (var pc = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName)))
        {
            await pc.Database.MigrateAsync();
        }
        await using (var ig = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName)))
        {
            await ig.Database.MigrateAsync();
        }
        await using (var pr = new ProcurementDbContext(ThrowawayDatabase.Procurement(_dbName), SystemBranchScope.Create()))
        {
            await pr.Database.MigrateAsync();
        }

        await SeedMasterDataAsync();

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddSingleton(TimeProvider.System);
        sc.AddScoped<BranchScopeHolder>();
        sc.AddScoped<ICurrentBranchScope>(sp => sp.GetRequiredService<BranchScopeHolder>().Scope);
        sc.AddScoped<IBranchScopeProvider, BranchScopeProvider>();
        sc.AddScoped<PlatformSharedServices>();
        sc.AddScoped<IAuditWriter>(sp => sp.GetRequiredService<PlatformSharedServices>());
        sc.AddScoped<IIdempotencyStore>(sp => sp.GetRequiredService<PlatformSharedServices>());
        sc.AddScoped<IDocumentSequenceService>(sp => sp.GetRequiredService<PlatformSharedServices>());
        sc.AddScoped<SupplyForge.MasterData.Contracts.Warehouse.IWarehouseBranchResolver, WarehouseBranchResolver>();
        sc.AddScoped<Outbox>();
        sc.AddScoped<IOutbox>(sp => sp.GetRequiredService<Outbox>());
        sc.AddScoped<ICurrentUser>(_ => new TestCurrentUser());
        sc.AddScoped<ICorrelationIdProvider>(_ => new TestCorrelationIdProvider());
        sc.AddScoped<IBranchGuard>(sp => new BranchGuard(sp.GetRequiredService<ICurrentBranchScope>()));
        sc.AddScoped<SupplyForge.PlatformCore.Contracts.Security.IPermissionResolver, FakePermissionResolver>();
        sc.AddScoped<RequisitionCommandService>();

        sc.AddDbContext<PlatformCoreDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", PlatformCoreDbContext.Schema)));
        sc.AddDbContext<MasterDataDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", MasterDataDbContext.Schema)));
        sc.AddDbContext<IntegrationsDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", IntegrationsDbContext.Schema)));
        sc.AddDbContext<ProcurementDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", ProcurementDbContext.Schema)));

        sc.AddScoped<IDbSessionFactory>(sp => new AmbientDbSessionFactory(
            sp.GetRequiredService<PlatformCoreDbContext>(),
            sp.GetRequiredService<IntegrationsDbContext>(),
            sp.GetRequiredService<MasterDataDbContext>(),
            sp.GetRequiredService<ProcurementDbContext>()));

        _services = sc.BuildServiceProvider();
    }

    public async Task DisposeAsync()
    {
        (_services as IDisposable)?.Dispose();
        await ThrowawayDatabase.DropAsync(_dbName);
    }

    private async Task SeedMasterDataAsync()
    {
        await using var md = new MasterDataDbContext(ThrowawayDatabase.MasterData(_dbName), SystemBranchScope.Create());

        var company = new Company
        {
            Id = Company.SingletonId,
            LegalName = "Test Company",
            BaseCurrency = "USD",
            Timezone = "UTC",
            DefaultLanguage = "en",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        md.Companies.Add(company);

        var branch1 = new Branch { Id = Guid.NewGuid(), Code = "BR1", Name = "Branch 1", IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        var branch3 = new Branch { Id = Guid.NewGuid(), Code = "BR3", Name = "Branch 3", IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        md.Branches.AddRange(branch1, branch3);

        var uomId = Guid.NewGuid();
        md.UnitsOfMeasure.Add(new UnitOfMeasure { Id = uomId, Code = "EA", Name = "Each", CreatedAt = DateTimeOffset.UtcNow });

        var product = new Product
        {
            Id = Guid.NewGuid(),
            Code = "PROD-001",
            Name = "Test Product",
            Status = "Active",
            BaseUnitOfMeasureId = uomId,
            CategoryId = null,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        md.Products.Add(product);

        var warehouse1 = new Warehouse { Id = Guid.NewGuid(), Code = "WH-001", Name = "Warehouse 1", BranchId = branch1.Id, IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        var warehouse3 = new Warehouse { Id = Guid.NewGuid(), Code = "WH-003", Name = "Warehouse 3", BranchId = branch3.Id, IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        md.Warehouses.AddRange(warehouse1, warehouse3);

        await md.SaveChangesAsync();

        _productId = product.Id;
        _warehouse1Id = warehouse1.Id;
        _warehouse3Id = warehouse3.Id;
        _branch1Id = branch1.Id;
        _branch3Id = branch3.Id;
    }

    private (IServiceScope Scope, RequisitionCommandService Service, ProcurementDbContext Db, BranchScopeHolder Holder) CreateSystemScope()
    {
        var scope = _services.CreateScope();
        var holder = scope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
        holder.Scope = SystemBranchScope.Create();
        var service = scope.ServiceProvider.GetRequiredService<RequisitionCommandService>();
        var db = scope.ServiceProvider.GetRequiredService<ProcurementDbContext>();
        return (scope, service, db, holder);
    }

    private async Task<(IServiceScope Scope, RequisitionCommandService Service, ProcurementDbContext Db, BranchScopeHolder Holder)> CreateBranchScopeAsync(Guid branchId)
    {
        var scope = _services.CreateScope();
        var holder = scope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
        // Branch scopes are built directly from the branch id; IBranchScopeProvider
        // resolves by user, not branch, so construct the single-branch scope here.
        holder.Scope = new RequestBranchScope(new[] { branchId }, isCompanyWide: false);
        var service = scope.ServiceProvider.GetRequiredService<RequisitionCommandService>();
        var db = scope.ServiceProvider.GetRequiredService<ProcurementDbContext>();
        return (scope, service, db, holder);
    }

    /// <summary>
    /// Creates a fresh scope whose current user is the approver (2222) with the
    /// approval permission granted and a branch scope for <paramref name="branchId"/>.
    /// Mirrors the Transfer suite's approver scope so the creator (1111) and the
    /// approver (2222) are distinct users for the no-self-approval tests.
    /// </summary>
    private (IServiceScope Scope, RequisitionCommandService Service, ProcurementDbContext Db, BranchScopeHolder Holder) CreateApproverScopeAsync(Guid branchId)
    {
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddSingleton(TimeProvider.System);
        sc.AddScoped<BranchScopeHolder>();
        sc.AddScoped<ICurrentBranchScope>(sp => sp.GetRequiredService<BranchScopeHolder>().Scope);
        sc.AddScoped<IBranchScopeProvider, BranchScopeProvider>();
        sc.AddScoped<PlatformSharedServices>();
        sc.AddScoped<IAuditWriter>(sp => sp.GetRequiredService<PlatformSharedServices>());
        sc.AddScoped<IIdempotencyStore>(sp => sp.GetRequiredService<PlatformSharedServices>());
        sc.AddScoped<IDocumentSequenceService>(sp => sp.GetRequiredService<PlatformSharedServices>());
        sc.AddScoped<SupplyForge.MasterData.Contracts.Warehouse.IWarehouseBranchResolver, WarehouseBranchResolver>();
        sc.AddScoped<Outbox>();
        sc.AddScoped<IOutbox>(sp => sp.GetRequiredService<Outbox>());
        sc.AddScoped<ICurrentUser>(_ => new TestApproverUser());
        sc.AddScoped<ICorrelationIdProvider>(_ => new TestCorrelationIdProvider());
        sc.AddScoped<IBranchGuard>(sp => new BranchGuard(sp.GetRequiredService<ICurrentBranchScope>()));
        sc.AddScoped<SupplyForge.PlatformCore.Contracts.Security.IPermissionResolver, FakePermissionResolver>();
        sc.AddScoped<RequisitionCommandService>();

        sc.AddDbContext<PlatformCoreDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", PlatformCoreDbContext.Schema)));
        sc.AddDbContext<MasterDataDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", MasterDataDbContext.Schema)));
        sc.AddDbContext<IntegrationsDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", IntegrationsDbContext.Schema)));
        sc.AddDbContext<ProcurementDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", ProcurementDbContext.Schema)));

        sc.AddScoped<IDbSessionFactory>(sp => new AmbientDbSessionFactory(
            sp.GetRequiredService<PlatformCoreDbContext>(),
            sp.GetRequiredService<IntegrationsDbContext>(),
            sp.GetRequiredService<MasterDataDbContext>(),
            sp.GetRequiredService<ProcurementDbContext>()));

        var scope = sc.BuildServiceProvider().CreateScope();
        var holder = scope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
        holder.Scope = new RequestBranchScope(new[] { branchId }, isCompanyWide: false);
        var service = scope.ServiceProvider.GetRequiredService<RequisitionCommandService>();
        var db = scope.ServiceProvider.GetRequiredService<ProcurementDbContext>();
        return (scope, service, db, holder);
    }

    private static CreateRequisitionCommand ValidCommand(Guid warehouseId) =>
        new(warehouseId, "Need parts", new List<RequisitionLineInput>
        {
            new(Guid.NewGuid(), 5m, "EA", null),
        });

    [Fact]
    public async Task PRC_001_CreateRequisition_PersistsDraftWithLines()
    {
        var (scope, service, db, _) = CreateSystemScope();
        try
        {
            Guid id = await service.CreateRequisitionAsync(ValidCommand(_warehouse1Id), "create-1");

            PurchaseRequisition? requisition = await db.PurchaseRequisitions
                .Include(r => r.Lines)
                .FirstAsync(r => r.Id == id);

            Assert.Equal(RequisitionStatus.Draft, requisition.Status);
            Assert.Null(requisition.RequisitionNumber);
            Assert.Equal(_branch1Id, requisition.BranchId);
            Assert.Single(requisition.Lines);
            Assert.Equal(5m, requisition.Lines.First().Qty);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task PRC_002_SubmitRequisition_AllocatesDocumentNumber()
    {
        var (scope, service, db, _) = CreateSystemScope();
        try
        {
            Guid id = await service.CreateRequisitionAsync(ValidCommand(_warehouse1Id), "create-2");
            await service.SubmitRequisitionAsync(id, "submit-2");

            PurchaseRequisition? requisition = await db.PurchaseRequisitions.FindAsync(id);
            Assert.NotNull(requisition);
            Assert.Equal(RequisitionStatus.Submitted, requisition.Status);
            Assert.Equal("REQ000001", requisition.RequisitionNumber);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task PRC_002_SubmitRequisition_EmitsRequisitionSubmittedOutbox()
    {
        var (scope, service, _, _) = CreateSystemScope();
        try
        {
            Guid id = await service.CreateRequisitionAsync(ValidCommand(_warehouse1Id), "create-3");
            await service.SubmitRequisitionAsync(id, "submit-3");

            await using var integrations = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
            var message = await integrations.OutboxMessages
                .Where(m => m.EventType == "RequisitionSubmitted")
                .OrderByDescending(m => m.OccurredAt)
                .FirstOrDefaultAsync();

            Assert.NotNull(message);
            Assert.Equal("1", message!.Version.ToString());
            Assert.Equal(_branch1Id.ToString(), message.BranchId);
            Assert.Contains(id.ToString(), message.PayloadJson);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task PRC_002_SubmitRequisition_EmitsApprovalRequestedOutbox()
    {
        var (scope, service, _, _) = CreateSystemScope();
        try
        {
            Guid id = await service.CreateRequisitionAsync(ValidCommand(_warehouse1Id), "create-approval-req");
            await service.SubmitRequisitionAsync(id, "submit-approval-req");

            await using var integrations = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
            var message = await integrations.OutboxMessages
                .Where(m => m.EventType == "ApprovalRequested")
                .OrderByDescending(m => m.OccurredAt)
                .FirstOrDefaultAsync();

            Assert.NotNull(message);
            Assert.Equal("1", message!.Version.ToString());
            Assert.Equal(_branch1Id.ToString(), message.BranchId);
            Assert.Contains(id.ToString(), message.PayloadJson);
            Assert.Contains("Requisition", message.PayloadJson);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task PRC_002_SubmitRequisition_TransactionalAtomicity_StateAuditOutbox()
    {
        var (scope, service, _, _) = CreateSystemScope();
        try
        {
            Guid id = await service.CreateRequisitionAsync(ValidCommand(_warehouse1Id), "create-txn-atomic");
            await service.SubmitRequisitionAsync(id, "submit-txn-atomic");

            // State persisted
            await using var proc = new ProcurementDbContext(ThrowawayDatabase.Procurement(_dbName), SystemBranchScope.Create());
            var requisition = await proc.PurchaseRequisitions.FindAsync(id);
            Assert.NotNull(requisition);
            Assert.Equal(RequisitionStatus.Submitted, requisition.Status);
            Assert.NotNull(requisition.RequisitionNumber);

            // Audit written
            await using var plat = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
            bool audited = await plat.AuditLogs.AnyAsync(a => a.Action == "RequisitionSubmitted"
                && a.EntityId == id.ToString());
            Assert.True(audited);

            // Both outbox events written in the same transaction
            await using var ig = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
            bool submitted = await ig.OutboxMessages.AnyAsync(m => m.EventType == "RequisitionSubmitted"
                && m.PayloadJson.Contains(id.ToString()));
            bool approvalRequested = await ig.OutboxMessages.AnyAsync(m => m.EventType == "ApprovalRequested"
                && m.PayloadJson.Contains(id.ToString()));
            Assert.True(submitted);
            Assert.True(approvalRequested);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task PRC_002_CancelRequisition_DraftToCancelled()
    {
        var (scope, service, db, _) = CreateSystemScope();
        try
        {
            Guid id = await service.CreateRequisitionAsync(ValidCommand(_warehouse1Id), "create-4");
            await service.CancelRequisitionAsync(id, "cancel-4");

            PurchaseRequisition? requisition = await db.PurchaseRequisitions.FindAsync(id);
            Assert.NotNull(requisition);
            Assert.Equal(RequisitionStatus.Cancelled, requisition.Status);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task PRC_002_BranchIsolation_ForeignBranch404()
    {
        // A requisition owned by branch 3, created under system scope.
        Guid id;
        var (sysScope, sysService, _, _) = CreateSystemScope();
        try
        {
            id = await sysService.CreateRequisitionAsync(ValidCommand(_warehouse3Id), "create-foreign");
        }
        finally
        {
            sysScope.Dispose();
        }

        // A caller scoped to branch 1 cannot submit it (BRN-011/012 → 404).
        var (scope, service, _, _) = await CreateBranchScopeAsync(_branch1Id);
        try
        {
            await Assert.ThrowsAsync<BranchNotFoundException>(() =>
                service.SubmitRequisitionAsync(id, "submit-foreign"));
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task PRC_001_ValidateWarehouseNotFound_404()
    {
        var (scope, service, _, _) = CreateSystemScope();
        try
        {
            await Assert.ThrowsAsync<BranchNotFoundException>(() =>
                service.CreateRequisitionAsync(ValidCommand(Guid.NewGuid()), "create-404"));
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task PRC_002_Idempotency_ReplaySameKeySamePayload()
    {
        var (scope, service, db, _) = CreateSystemScope();
        try
        {
            var command = ValidCommand(_warehouse1Id);
            Guid first = await service.CreateRequisitionAsync(command, "idem-replay");
            Guid second = await service.CreateRequisitionAsync(command, "idem-replay");

            Assert.Equal(first, second);
            Assert.Equal(1, await db.PurchaseRequisitions.CountAsync());
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task PRC_002_Idempotency_PayloadMismatch409()
    {
        var (scope, service, _, _) = CreateSystemScope();
        try
        {
            await service.CreateRequisitionAsync(ValidCommand(_warehouse1Id), "idem-mismatch");

            var different = new CreateRequisitionCommand(_warehouse1Id, "different", new List<RequisitionLineInput>
            {
                new(Guid.NewGuid(), 9m, "KG", null),
            });

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.CreateRequisitionAsync(different, "idem-mismatch"));
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task PRC_002_Idempotency_ConcurrentSameKey_OneWins()
    {
        var (scope1, service1, _, _) = CreateSystemScope();
        var (scope2, service2, _, _) = CreateSystemScope();
        try
        {
            var command = ValidCommand(_warehouse1Id);
            Task<bool> t1 = Wrap(service1.CreateRequisitionAsync(command, "idem-concurrent"));
            Task<bool> t2 = Wrap(service2.CreateRequisitionAsync(command, "idem-concurrent"));

            var results = await Task.WhenAll(t1, t2);
            // At least one execution succeeds; a concurrent loser either rejects
            // as InProgress or observes AlreadyCompleted. The invariant is one row.
            Assert.Contains(true, results);
            await using var verify = new ProcurementDbContext(ThrowawayDatabase.Procurement(_dbName), SystemBranchScope.Create());
            Assert.Equal(1, await verify.PurchaseRequisitions.CountAsync());
        }
        finally
        {
            scope1.Dispose();
            scope2.Dispose();
        }
    }

    [Fact]
    public async Task PRC_002_ConcurrentSubmit_ConcurrencyException()
    {
        Guid id;
        var (sysScope, sysService, _, _) = CreateSystemScope();
        try
        {
            id = await sysService.CreateRequisitionAsync(ValidCommand(_warehouse1Id), "create-concurrent-submit");
        }
        finally
        {
            sysScope.Dispose();
        }

        var (scope1, service1, _, _) = CreateSystemScope();
        var (scope2, service2, _, _) = CreateSystemScope();
        try
        {
            Task t1 = service1.SubmitRequisitionAsync(id, "submit-concurrent-a");
            Task t2 = service2.SubmitRequisitionAsync(id, "submit-concurrent-b");

            var completed = await Task.WhenAll(Wrap(t1), Wrap(t2));
            // At most one submit may succeed; a concurrent loser must fail
            // (rowversion concurrency or the Draft guard) — never both succeed.
            Assert.True(completed.Count(c => c) <= 1);
        }
        finally
        {
            scope1.Dispose();
            scope2.Dispose();
        }
    }

    [Fact]
    public async Task MOD_TXN_01_SubmitRequisition_Rollback_NoPartialWrites()
    {
        // Begin one ambient session, perform side effects across four modules,
        // then roll back. Fresh contexts must show no row in any module.
        var (scope, _, _, _) = CreateSystemScope();
        try
        {
            var sp = scope.ServiceProvider;
            var procurement = sp.GetRequiredService<ProcurementDbContext>();
            var platform = sp.GetRequiredService<PlatformCoreDbContext>();
            var integrations = sp.GetRequiredService<IntegrationsDbContext>();
            var idempotency = sp.GetRequiredService<IIdempotencyStore>();
            var sequences = sp.GetRequiredService<IDocumentSequenceService>();
            var audit = sp.GetRequiredService<IAuditWriter>();
            var outbox = sp.GetRequiredService<IOutbox>();
            var sessionFactory = sp.GetRequiredService<IDbSessionFactory>();

            await using IDbSession session = await sessionFactory.BeginAsync();

            string key = "txn-rollback-key";
            await idempotency.TryClaimAsync(key, "hash", default);
            await sequences.NextAsync("procurement", "REQ", 6, default);
            await audit.WriteAsync("User", null, "TestRollback", "PurchaseRequisition", Guid.NewGuid().ToString(), _branch1Id.ToString(), null, default);
            await outbox.EnqueueAsync("TestRollback", "{}", 1, null, branchId: _branch1Id.ToString(), cancellationToken: default);

            var requisition = new PurchaseRequisition
            {
                Id = Guid.NewGuid(),
                BranchId = _branch1Id,
                Status = RequisitionStatus.Draft,
                DestinationWarehouseId = _warehouse1Id,
                CreatedAt = DateTimeOffset.UtcNow,
            };
            procurement.PurchaseRequisitions.Add(requisition);
            await procurement.SaveChangesAsync();

            await session.RollbackAsync();

            await using var verifyProc = new ProcurementDbContext(ThrowawayDatabase.Procurement(_dbName), SystemBranchScope.Create());
            await using var verifyPlat = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
            await using var verifyIg = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));

            Assert.Empty(verifyProc.PurchaseRequisitions);
            Assert.Empty(verifyPlat.IdempotencyKeys.Where(k => k.Key == key));
            Assert.Empty(verifyPlat.AuditLogs.Where(a => a.Action == "TestRollback"));
            Assert.Empty(verifyIg.OutboxMessages.Where(m => m.EventType == "TestRollback"));
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task MOD_TXN_05_CreateRequisition_Rollback_OnInvalidInput()
    {
        var (scope, service, _, _) = CreateSystemScope();
        try
        {
            var invalid = new CreateRequisitionCommand(_warehouse1Id, "bad", new List<RequisitionLineInput>
            {
                new(Guid.NewGuid(), 0m, "EA", null),
            });

            await Assert.ThrowsAsync<ArgumentException>(() =>
                service.CreateRequisitionAsync(invalid, "create-invalid"));

            await using var verify = new ProcurementDbContext(ThrowawayDatabase.Procurement(_dbName), SystemBranchScope.Create());
            Assert.Empty(verify.PurchaseRequisitions);
        }
        finally
        {
            scope.Dispose();
        }
    }

    /// <summary>
    /// Creates and submits a requisition as the creator (1111) under system scope,
    /// leaving it in Submitted for an approver (2222) to act on.
    /// </summary>
    private async Task<Guid> CreateSubmittedRequisitionAsync(string createKey, string submitKey)
    {
        var (scope, service, _, _) = CreateSystemScope();
        try
        {
            Guid id = await service.CreateRequisitionAsync(ValidCommand(_warehouse1Id), createKey);
            await service.SubmitRequisitionAsync(id, submitKey);
            return id;
        }
        finally
        {
            scope.Dispose();
        }
    }

    private async Task<PurchaseRequisition> ReadRequisitionAsync(Guid id)
    {
        await using var db = new ProcurementDbContext(ThrowawayDatabase.Procurement(_dbName), SystemBranchScope.Create());
        return await db.PurchaseRequisitions.Include(r => r.Lines).FirstAsync(r => r.Id == id);
    }

    [Fact]
    public async Task PRC_003_ApproveRequisition_Success_OutboxAndAudit()
    {
        Guid id = await CreateSubmittedRequisitionAsync("create-approve-ok", "submit-approve-ok");

        var (scope, service, db, _) = CreateApproverScopeAsync(_branch1Id);
        try
        {
            await service.ApproveRequisitionAsync(id, "approve-ok-1", "Looks good");

            PurchaseRequisition? approved = await db.PurchaseRequisitions.FindAsync(id);
            Assert.NotNull(approved);
            Assert.Equal(RequisitionStatus.Approved, approved!.Status);
            Assert.Equal(Guid.Parse("22222222-2222-2222-2222-222222222222"), approved.ApprovedByUserId);

            // Audit entry
            await using var plat = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
            bool audited = await plat.AuditLogs.AnyAsync(a => a.Action == "RequisitionApproved"
                && a.EntityId == id.ToString());
            Assert.True(audited);

            // ADR-007 outbox: ApprovalDecided with decision Approved
            await using var ig = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
            var message = await ig.OutboxMessages
                .Where(m => m.EventType == "ApprovalDecided")
                .OrderByDescending(m => m.OccurredAt)
                .FirstOrDefaultAsync();
            Assert.NotNull(message);
            Assert.Contains("Approved", message!.PayloadJson);
            Assert.Contains(id.ToString(), message.PayloadJson);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task PRC_003_Approve_NonApprover_Denied()
    {
        Guid id = await CreateSubmittedRequisitionAsync("create-nonapprover", "submit-nonapprover");

        // Creator (1111) has no approval permission → UnauthorizedAccessException.
        var (scope, service, _, _) = CreateSystemScope();
        try
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                service.ApproveRequisitionAsync(id, "approve-nonapprover", "nope"));
        }
        finally
        {
            scope.Dispose();
        }

        // Still Submitted, not Approved.
        PurchaseRequisition? after = await ReadRequisitionAsync(id);
        Assert.Equal(RequisitionStatus.Submitted, after!.Status);
    }

    [Fact]
    public async Task PRC_003_Approve_SelfApproval_Denied()
    {
        // Approver (2222) creates, submits AND approves their own requisition.
        Guid id;
        var (createScope, createService, _, _) = CreateApproverScopeAsync(_branch1Id);
        try
        {
            id = await createService.CreateRequisitionAsync(ValidCommand(_warehouse1Id), "create-self");
            await createService.SubmitRequisitionAsync(id, "submit-self");
        }
        finally
        {
            createScope.Dispose();
        }

        var (approveScope, approveService, _, _) = CreateApproverScopeAsync(_branch1Id);
        try
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                approveService.ApproveRequisitionAsync(id, "approve-self", "self"));
        }
        finally
        {
            approveScope.Dispose();
        }

        PurchaseRequisition? after = await ReadRequisitionAsync(id);
        Assert.Equal(RequisitionStatus.Submitted, after!.Status);
    }

    [Fact]
    public async Task PRC_003_Approve_WrongBranch_Denied()
    {
        // Requisition owned by branch 3 (warehouse3).
        Guid id;
        var (sysScope, sysService, _, _) = CreateSystemScope();
        try
        {
            id = await sysService.CreateRequisitionAsync(ValidCommand(_warehouse3Id), "create-wrongbranch");
            await sysService.SubmitRequisitionAsync(id, "submit-wrongbranch");
        }
        finally
        {
            sysScope.Dispose();
        }

        // Approver scoped to branch 1 cannot approve a branch-3 requisition.
        var (scope, service, _, _) = CreateApproverScopeAsync(_branch1Id);
        try
        {
            await Assert.ThrowsAsync<BranchNotFoundException>(() =>
                service.ApproveRequisitionAsync(id, "approve-wrongbranch", "wrong"));
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task PRC_003_Approve_StaleState_Denied()
    {
        Guid id = await CreateSubmittedRequisitionAsync("create-stale", "submit-stale");

        // Approve once (2222) → Approved.
        var (scope1, service1, _, _) = CreateApproverScopeAsync(_branch1Id);
        try
        {
            await service1.ApproveRequisitionAsync(id, "approve-stale-1", "first");
        }
        finally
        {
            scope1.Dispose();
        }

        // Second approve on the now-Approved (stale) requisition → InvalidOperationException.
        var (scope2, service2, _, _) = CreateApproverScopeAsync(_branch1Id);
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service2.ApproveRequisitionAsync(id, "approve-stale-2", "second"));
        }
        finally
        {
            scope2.Dispose();
        }
    }

    [Fact]
    public async Task PRC_003_RejectRequisition_Success_OutboxAndAudit()
    {
        Guid id = await CreateSubmittedRequisitionAsync("create-reject-ok", "submit-reject-ok");

        var (scope, service, db, _) = CreateApproverScopeAsync(_branch1Id);
        try
        {
            await service.RejectRequisitionAsync(id, "reject-ok-1", "Not needed");

            PurchaseRequisition? rejected = await db.PurchaseRequisitions.FindAsync(id);
            Assert.NotNull(rejected);
            Assert.Equal(RequisitionStatus.Rejected, rejected!.Status);
            Assert.Equal(Guid.Parse("22222222-2222-2222-2222-222222222222"), rejected.ApprovedByUserId);

            await using var plat = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
            bool audited = await plat.AuditLogs.AnyAsync(a => a.Action == "RequisitionRejected"
                && a.EntityId == id.ToString());
            Assert.True(audited);

            await using var ig = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
            var message = await ig.OutboxMessages
                .Where(m => m.EventType == "ApprovalDecided")
                .OrderByDescending(m => m.OccurredAt)
                .FirstOrDefaultAsync();
            Assert.NotNull(message);
            Assert.Contains("Rejected", message!.PayloadJson);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task PRC_003_ReturnForChangeRequisition_Success()
    {
        Guid id = await CreateSubmittedRequisitionAsync("create-return-ok", "submit-return-ok");

        var (scope, service, db, _) = CreateApproverScopeAsync(_branch1Id);
        try
        {
            await service.ReturnForChangeAsync(id, "return-ok-1", "Fix the qty");

            PurchaseRequisition? returned = await db.PurchaseRequisitions.FindAsync(id);
            Assert.NotNull(returned);
            Assert.Equal(RequisitionStatus.ReturnedForChange, returned!.Status);
            Assert.Equal(Guid.Parse("22222222-2222-2222-2222-222222222222"), returned.ApprovedByUserId);

            await using var plat = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
            bool audited = await plat.AuditLogs.AnyAsync(a => a.Action == "RequisitionReturnedForChange"
                && a.EntityId == id.ToString());
            Assert.True(audited);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task PRC_003_ConcurrentApprove_OneSucceedsOneConflicts()
    {
        Guid id = await CreateSubmittedRequisitionAsync("create-concurrent-approve", "submit-concurrent-approve");

        var (scope1, service1, _, _) = CreateApproverScopeAsync(_branch1Id);
        var (scope2, service2, _, _) = CreateApproverScopeAsync(_branch1Id);
        try
        {
            // Two different idempotency keys, both as approver 2222, on the same
            // requisition. At most one may win the rowversion; the loser must
            // surface as a deterministic conflict (never a double approval).
            Task t1 = service1.ApproveRequisitionAsync(id, "approve-concurrent-a", "first");
            Task t2 = service2.ApproveRequisitionAsync(id, "approve-concurrent-b", "second");

            var results = await Task.WhenAll(Wrap(t1), Wrap(t2));
            Assert.True(results.Count(c => c) <= 1);

            PurchaseRequisition? final = await ReadRequisitionAsync(id);
            Assert.Equal(RequisitionStatus.Approved, final!.Status);
        }
        finally
        {
            scope1.Dispose();
            scope2.Dispose();
        }
    }

    [Fact]
    public async Task PRC_003_IdempotentReplay_SameKey_NoDoubleDecide()
    {
        Guid id = await CreateSubmittedRequisitionAsync("create-idem-replay", "submit-idem-replay");

        var (scope, service, _, _) = CreateApproverScopeAsync(_branch1Id);
        try
        {
            // Same key + same comment: the replay is a no-op.
            await service.ApproveRequisitionAsync(id, "approve-idem-replay", "approve");
            await service.ApproveRequisitionAsync(id, "approve-idem-replay", "approve");

            PurchaseRequisition? final = await ReadRequisitionAsync(id);
            Assert.Equal(RequisitionStatus.Approved, final!.Status);
            Assert.Equal(Guid.Parse("22222222-2222-2222-2222-222222222222"), final.ApprovedByUserId);
        }
        finally
        {
            scope.Dispose();
        }

        // Exactly one ApprovalDecided outbox for the single decision.
        await using var ig = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
        int decided = await ig.OutboxMessages.CountAsync(m => m.EventType == "ApprovalDecided"
            && m.PayloadJson.Contains(id.ToString()));
        Assert.Equal(1, decided);
    }

    [Fact]
    public async Task PRC_003_Idempotency_PayloadMismatch_DifferentComment()
    {
        Guid id = await CreateSubmittedRequisitionAsync("create-idem-mismatch", "submit-idem-mismatch");

        var (scope, service, _, _) = CreateApproverScopeAsync(_branch1Id);
        try
        {
            await service.ApproveRequisitionAsync(id, "approve-idem-mismatch", "first comment");

            // Same key, different comment → deterministic IDEM-04 payload mismatch.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.ApproveRequisitionAsync(id, "approve-idem-mismatch", "different comment"));
        }
        finally
        {
            scope.Dispose();
        }
    }

    private static async Task<bool> Wrap(Task task)
    {
        try
        {
            await task;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private sealed class TestCurrentUser : ICurrentUser
    {
        private static readonly Guid FixedUserId = Guid.Parse("11111111-1111-1111-1111-111111111111");

        public Guid? UserId => FixedUserId;
        public bool IsAuthenticated => true;
    }

    private sealed class TestApproverUser : ICurrentUser
    {
        private static readonly Guid ApproverUserId = Guid.Parse("22222222-2222-2222-2222-222222222222");

        public Guid? UserId => ApproverUserId;
        public bool IsAuthenticated => true;
    }

    private sealed class FakePermissionResolver : IPermissionResolver
    {
        private static readonly Guid ApproverUserId = Guid.Parse("22222222-2222-2222-2222-222222222222");

        public Task<bool> HasPermissionAsync(Guid userId, string permissionCode, CancellationToken cancellationToken = default)
        {
            // Only the approver (2222) holds the approval permission; the creator
            // (1111) is denied so the authorization gate is exercised.
            if (userId == ApproverUserId && permissionCode == "perm:approval.approve")
            {
                return Task.FromResult(true);
            }
            return Task.FromResult(false);
        }
    }

    private sealed class TestCorrelationIdProvider : ICorrelationIdProvider
    {
        public string? GetCorrelationId() => "corr-integration";
    }
}