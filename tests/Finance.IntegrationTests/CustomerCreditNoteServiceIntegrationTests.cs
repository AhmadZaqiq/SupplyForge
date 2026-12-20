using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;

namespace SupplyForge.Finance.IntegrationTests;

/// <summary>
/// Integration tests for CustomerCreditNoteService (FIN-025 INC2) on real
/// SQL Server throwaway databases. The shared development database is
/// never modified. Requirement IDs in every test name (NFR-051).
/// </summary>
public sealed class CustomerCreditNoteServiceIntegrationTests : IAsyncLifetime
{
    private readonly string _dbName;
    private FinanceDbContext _db = null!;
    private CustomerCreditNoteService _service = null!;
    private readonly Guid _branchId = Guid.NewGuid();

    public CustomerCreditNoteServiceIntegrationTests()
    {
        _dbName = ThrowawayDatabase.NewName("FinanceCn");
    }

    public async Task InitializeAsync()
    {
        try
        {
            await ThrowawayDatabase.CreateAsync(_dbName);
            _db = new FinanceDbContext(ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());
            await _db.Database.MigrateAsync();
            _service = BuildService(_db);
        }
        catch
        {
            await ThrowawayDatabase.CleanupAfterFailedInitializeAsync(_dbName);
            throw;
        }
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await ThrowawayDatabase.DropAsync(_dbName);
    }

    private async Task<(CustomerInvoice Invoice, Guid CustomerId)> SeedInvoiceAsync(
        decimal total, CustomerInvoiceStatus status, decimal? exposure = null)
    {
        var customerId = Guid.NewGuid();
        var invoice = new CustomerInvoice
        {
            Id = Guid.NewGuid(),
            InvoiceNumber = $"INV-{Guid.NewGuid():N}"[..20],
            DispatchId = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = _branchId,
            CustomerId = customerId,
            InvoiceDate = DateTimeOffset.UtcNow,
            DueDate = DateTimeOffset.UtcNow.AddDays(30),
            Subtotal = total,
            TotalAmount = total,
            Status = status,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        };
        _db.CustomerInvoices.Add(invoice);
        if (exposure is { } amount)
        {
            _db.CustomerCreditExposures.Add(new CustomerCreditExposure
            {
                Id = Guid.NewGuid(),
                CustomerId = customerId,
                OutstandingInvoices = amount,
                Version = 0,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                RowVersion = new byte[8],
            });
        }
        await _db.SaveChangesAsync();
        return (invoice, customerId);
    }

    private async Task SeedAllocationAsync(Guid invoiceId, Guid customerId, decimal amount)
    {
        var payment = new CustomerPayment
        {
            Id = Guid.NewGuid(),
            CustomerId = customerId,
            PaymentDate = DateTimeOffset.UtcNow,
            Method = "Transfer",
            Reference = $"REF-{Guid.NewGuid():N}"[..16],
            Amount = amount,
            RecordingBranchId = _branchId,
            Status = CustomerPaymentStatus.Recorded,
            IdempotencyKey = $"seed:{Guid.NewGuid():N}",
            UnallocatedAmount = 0m,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        };
        _db.CustomerPayments.Add(payment);
        _db.CustomerPaymentAllocations.Add(new CustomerPaymentAllocation
        {
            Id = Guid.NewGuid(),
            PaymentId = payment.Id,
            CustomerInvoiceId = invoiceId,
            RecordingBranchId = _branchId,
            InvoiceBranchId = _branchId,
            Amount = amount,
            AllocatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        });
        await _db.SaveChangesAsync();
    }

    [Fact]
    public async Task FIN_025_Integration_Apply_WorkedExample_EndToEnd()
    {
        var (invoice, customerId) = await SeedInvoiceAsync(
            1000m, CustomerInvoiceStatus.PartiallyPaid, exposure: 400m);
        await SeedAllocationAsync(invoice.Id, customerId, 600m);

        var note = await _service.CreateCreditNoteAsync(invoice.Id, "CN-IT1", 200m, "Damaged goods");
        var applied = await _service.ApplyCreditNoteAsync(note.Id);

        Assert.Equal(CustomerCreditNoteStatus.Applied, applied.Status);
        Assert.Equal(CustomerInvoiceStatus.PartiallyPaid,
            (await _db.CustomerInvoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id)).Status);
        Assert.Equal(200m, (await _db.CustomerCreditExposures.AsNoTracking()
            .SingleAsync(e => e.CustomerId == customerId)).OutstandingInvoices);
    }

    [Fact]
    public async Task FIN_025_Integration_Apply_CumulativeCap_EnforcedSequentially()
    {
        var (invoice, customerId) = await SeedInvoiceAsync(
            1000m, CustomerInvoiceStatus.Paid, exposure: 0m);
        await SeedAllocationAsync(invoice.Id, customerId, 1000m);

        var first = await _service.CreateCreditNoteAsync(invoice.Id, "CN-IT2", 700m, "r1");
        var second = await _service.CreateCreditNoteAsync(invoice.Id, "CN-IT3", 400m, "r2");
        await _service.ApplyCreditNoteAsync(first.Id);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.ApplyCreditNoteAsync(second.Id));
        Assert.Contains("FIN-CALC-13", ex.Message);
        Assert.Equal(CustomerCreditNoteStatus.Draft,
            (await _db.CustomerCreditNotes.AsNoTracking().SingleAsync(n => n.Id == second.Id)).Status);
    }

    [Fact]
    public async Task FIN_025_Integration_Create_SameKeyReplay_NoDuplicateNote()
    {
        var (invoice, _) = await SeedInvoiceAsync(100m, CustomerInvoiceStatus.Issued);

        var first = await _service.CreateCreditNoteAsync(
            invoice.Id, "CN-IT4", 10m, "r", idempotencyKey: "cn-create-1");
        var second = await _service.CreateCreditNoteAsync(
            invoice.Id, "CN-IT4", 10m, "r", idempotencyKey: "cn-create-1");

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(1, await _db.CustomerCreditNotes.CountAsync(n => n.NoteNumber == "CN-IT4"));
    }

    private CustomerCreditNoteService BuildService(FinanceDbContext db) => new(
        db,
        new IntegrationFakeCurrentUser(Guid.NewGuid()),
        new IntegrationFakePermissionResolver(),
        new IntegrationFakeCorrelationIdProvider(),
        new IntegrationFakeSessionFactory(),
        new IntegrationFakeBranchGuard(_branchId),
        new IntegrationFakeAuditWriter(),
        new IntegrationFakeIdempotencyStore());

    private sealed class IntegrationFakeCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserId { get; } = userId;
        public bool IsAuthenticated => true;
    }

    private sealed class IntegrationFakePermissionResolver : IPermissionResolver
    {
        public Task<bool> HasPermissionAsync(
            Guid userId, string permissionCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class IntegrationFakeCorrelationIdProvider : ICorrelationIdProvider
    {
        public string? GetCorrelationId() => "corr-int";
    }

    private sealed class IntegrationFakeSessionFactory : IDbSessionFactory
    {
        public Task<IDbSession> BeginAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IDbSession>(new IntegrationFakeSession());

        private sealed class IntegrationFakeSession : IDbSession
        {
            public bool IsCompleted => false;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            public Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task RollbackAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        }
    }

    private sealed class IntegrationFakeBranchGuard(Guid branchId) : IBranchGuard
    {
        public bool CanAccessAllBranches => false;
        public bool CanAccess(Guid id) => id == branchId;
        public void RequireAccess(Guid id)
        {
            if (!CanAccess(id))
                throw new InvalidOperationException($"Branch {id} is not accessible.");
        }
        public bool TryRequireAccess(Guid id) => CanAccess(id);
    }

    private sealed class IntegrationFakeAuditWriter : IAuditWriter
    {
        public Task WriteAsync(
            string actorType, string? actorId, string action, string? entityType,
            string? entityId, string? branchId, string? detailsJson,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class IntegrationFakeIdempotencyStore : IIdempotencyStore
    {
        private readonly Dictionary<string, (string PayloadHash, bool Completed, string? Snapshot)> _store = new();
        public Task<IdempotencyClaimResult> TryClaimAsync(
            string key, string payloadHash, CancellationToken cancellationToken = default)
        {
            if (_store.TryGetValue(key, out var existing))
            {
                if (existing.Completed)
                {
                    if (existing.PayloadHash != payloadHash)
                        return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.PayloadMismatch));
                    return Task.FromResult(
                        new IdempotencyClaimResult(IdempotencyClaimStatus.AlreadyCompleted, existing.Snapshot));
                }
                if (existing.PayloadHash != payloadHash)
                    return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.PayloadMismatch));
                return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.InProgress));
            }
            _store[key] = (payloadHash, false, null);
            return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.Claimed));
        }
        public Task CompleteAsync(string key, string? responseSnapshotJson, CancellationToken cancellationToken = default)
        {
            if (_store.ContainsKey(key))
                _store[key] = (_store[key].PayloadHash, true, responseSnapshotJson);
            return Task.CompletedTask;
        }
        public Task ReleaseAsync(string key, CancellationToken cancellationToken = default)
        {
            _store.Remove(key);
            return Task.CompletedTask;
        }
    }
}
