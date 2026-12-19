using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Contracts.Credit;
using SupplyForge.Finance.Contracts.InvoiceGeneration;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.MasterData.Contracts.Customer;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Outbox;
using SupplyForge.Shared.Sequencing;

namespace SupplyForge.Finance.Infrastructure.Services;

/// <summary>
/// Domain service for invoice generation (B1: FIN-027…039, FIN-029a).
/// Manages the InvoiceGeneration state machine per DispatchId:
/// NotStarted → Pending → Succeeded | Failed | Skipped.
/// On success: creates CustomerInvoice, releases proportional open-order
/// credit exposure via IReleaseCredit (MOD-15/MOD-17), publishes InvoiceIssued
/// outbox event.
/// </summary>
public sealed class InvoiceGenerationService
{
    private const string SequenceScope = "finance";
    private const string SequencePrefix = "INV";
    private const int SequencePadWidth = 8;

    private readonly FinanceDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IPermissionResolver _permissionResolver;
    private readonly ICorrelationIdProvider _correlationIdProvider;
    private readonly IIdempotencyStore _idempotency;
    private readonly IOutbox _outbox;
    private readonly IDbSessionFactory _sessionFactory;
    private readonly IBranchGuard _branchGuard;
    private readonly IAuditWriter _audit;
    private readonly IDocumentSequenceService? _documentSequences;
    private readonly IReleaseCredit? _releaseCredit;
    private readonly ICustomerQuery? _customerQuery;

    /// <summary>
    /// IDEM-06 / IDEM-07: dispatch→invoice derived keys are retained for at least
    /// 7 days (longer than the 72-hour default) so a late retry cannot double-invoice.
    /// </summary>
    private static readonly TimeSpan DispatchToInvoiceRetention = TimeSpan.FromDays(7);

    public InvoiceGenerationService(
        FinanceDbContext db,
        ICurrentUser currentUser,
        IPermissionResolver permissionResolver,
        ICorrelationIdProvider correlationIdProvider,
        IIdempotencyStore idempotency,
        IOutbox outbox,
        IDbSessionFactory sessionFactory,
        IBranchGuard branchGuard,
        IAuditWriter audit,
        // FIN-020 INC3: optional so existing constructions keep compiling;
        // production DI resolves all three (registered in Host). Invoice
        // creation fails closed when the sequence/release services are absent.
        IDocumentSequenceService? documentSequences = null,
        IReleaseCredit? releaseCredit = null,
        ICustomerQuery? customerQuery = null)
    {
        _db = db;
        _currentUser = currentUser;
        _permissionResolver = permissionResolver;
        _correlationIdProvider = correlationIdProvider;
        _idempotency = idempotency;
        _outbox = outbox;
        _sessionFactory = sessionFactory;
        _branchGuard = branchGuard;
        _audit = audit;
        _documentSequences = documentSequences;
        _releaseCredit = releaseCredit;
        _customerQuery = customerQuery;
    }

    /// <summary>
    /// Creates an InvoiceGeneration row (NotStarted) for a dispatch (FIN-027,
    /// FIN-028). Idempotent by dispatch id — same dispatch returns the existing
    /// row without creating a duplicate.
    /// Called by ShipmentDispatchedConsumer (event from Fulfillment, A4).
    /// </summary>
    public Task<Guid> CreateFromDispatchAsync(
        Guid dispatchId,
        Guid salesOrderId,
        Guid branchId,
        Guid customerId,
        CancellationToken ct = default) =>
        CreateFromDispatchAsync(dispatchId, salesOrderId, branchId, customerId, null, ct);

    /// <summary>
    /// FIN-020 (P1B): as above, plus the dispatch snapshot persisted on the
    /// generation row from the <c>ShipmentDispatched</c> payload (qty +
    /// frozen SO prices, FIN-021). A null snapshot is a pre-enrichment
    /// (legacy) event: the generation row is still created with no snapshot
    /// lines and the call does not fail (owner D4 condition); INC3 leaves
    /// such rows <c>AwaitingInvoice</c>. A non-null snapshot is validated
    /// before insert (FIN-020).
    /// </summary>
    public Task<Guid> CreateFromDispatchAsync(
        Guid dispatchId,
        Guid salesOrderId,
        Guid branchId,
        Guid customerId,
        IReadOnlyList<DispatchLineSnapshot>? snapshotLines,
        CancellationToken ct = default) =>
        CreateFromDispatchAsync(dispatchId, salesOrderId, branchId, customerId, snapshotLines, null, ct);

    /// <summary>
    /// FIN-020 INC3: as above, plus the dispatch timestamp persisted on the
    /// generation row (invoice-date source). Null on legacy events.
    /// </summary>
    public async Task<Guid> CreateFromDispatchAsync(
        Guid dispatchId,
        Guid salesOrderId,
        Guid branchId,
        Guid customerId,
        IReadOnlyList<DispatchLineSnapshot>? snapshotLines,
        DateTimeOffset? dispatchedAt,
        CancellationToken ct = default)
    {
        _branchGuard.RequireAccess(branchId);
        ValidateSnapshotLines(snapshotLines);

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey(dispatchId.ToString());
        string hash = ComputeHash(dispatchId, salesOrderId, branchId, customerId);

        IdempotencyClaimResult claim = await _idempotency.TryClaimWithRetentionAsync(
            key, hash, DispatchToInvoiceRetention, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                {
                    var existing = await _db.InvoiceGenerations
                        .IgnoreQueryFilters()
                        .FirstOrDefaultAsync(g => g.DispatchId == dispatchId, ct);
                    if (existing is null)
                    {
                        throw new InvalidOperationException(
                            "Idempotency replay found no InvoiceGeneration for the completed key (IDEM-03).");
                    }
                    await session.CommitAsync(ct);
                    return existing.Id;
                }
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on invoice generation create (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already processing this dispatch (IDEM-05).");
        }

        var generation = new InvoiceGeneration
        {
            Id = DeriveGenerationId(key),
            DispatchId = dispatchId,
            SalesOrderId = salesOrderId,
            BranchId = branchId,
            CustomerId = customerId,
            DispatchedAt = dispatchedAt,
            Status = InvoiceGenerationStatus.NotStarted,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

        _db.InvoiceGenerations.Add(generation);

        // FIN-020: persist the dispatch snapshot in the same TXN. Replay
        // returned above never reaches here, so snapshot rows are never
        // duplicated or overwritten (FIN-020a).
        if (snapshotLines is not null)
        {
            foreach (DispatchLineSnapshot line in snapshotLines)
            {
                _db.InvoiceGenerationLines.Add(new InvoiceGenerationLine
                {
                    Id = Guid.NewGuid(),
                    InvoiceGenerationId = generation.Id,
                    SalesOrderLineId = line.SalesOrderLineId,
                    ProductId = line.ProductId,
                    Qty = line.Qty,
                    UnitPrice = line.UnitPrice,
                    Discount = line.Discount,
                    TaxRate = line.TaxRate,
                    SalesOrderQty = line.SalesOrderQty,
                    SalesOrderNetAmount = line.SalesOrderNetAmount,
                    SalesOrderTaxAmount = line.SalesOrderTaxAmount,
                    SalesOrderTotalAmount = line.SalesOrderTotalAmount,
                });
            }
        }

        await _db.SaveChangesAsync(ct);

        await _audit.WriteAsync(
            actorType: "System",
            actorId: _currentUser.UserId?.ToString(),
            action: "InvoiceGenerationCreated",
            entityType: "InvoiceGeneration",
            entityId: generation.Id.ToString(),
            branchId: branchId.ToString(),
            detailsJson: null,
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
        return generation.Id;
    }

    /// <summary>
    /// FIN-020: validates an enriched dispatch snapshot before insert
    /// (mirrors the Shipping consumer guards). Null (legacy event) passes;
    /// a present-but-empty, duplicated or non-positive snapshot fails closed.
    /// </summary>
    private static void ValidateSnapshotLines(IReadOnlyList<DispatchLineSnapshot>? snapshotLines)
    {
        if (snapshotLines is null)
        {
            return;
        }

        if (snapshotLines.Count == 0)
        {
            throw new InvalidOperationException(
                "Dispatch snapshot carries no lines (FIN-020).");
        }

        if (snapshotLines.Any(l => l.Qty <= 0m))
        {
            throw new InvalidOperationException(
                "Dispatch snapshot line quantity must be positive (FIN-020).");
        }

        if (snapshotLines.Select(l => l.SalesOrderLineId).Distinct().Count() != snapshotLines.Count)
        {
            throw new InvalidOperationException(
                "Dispatch snapshot carries duplicate Sales Order lines (FIN-020).");
        }
    }

    /// <summary>
    /// Processes an InvoiceGeneration row through the state machine
    /// (FIN-027): NotStarted → Pending → Succeeded | Failed.
    /// On Succeeded: creates CustomerInvoice, releases proportional credit
    /// via IReleaseCredit (MOD-15/MOD-17), publishes InvoiceIssued outbox event.
    /// FIN-020 INC3: per-attempt process key (D6); snapshot-less rows stay
    /// AwaitingInvoice without failing (D4/D11); creation failures mark
    /// Failed in a fresh TXN after rollback, then rethrow (D6).
    /// </summary>
    public async Task ProcessGenerationAsync(Guid invoiceGenerationId, CancellationToken ct = default)
    {
        ProcessOutcome outcome = await ProcessCoreAsync(invoiceGenerationId, ct);
        if (outcome.CreationError is not null)
        {
            try
            {
                await MarkGenerationFailedAsync(
                    invoiceGenerationId, outcome.AttemptNumber, outcome.Key,
                    outcome.CreationError.Message, outcome.ExpectedRowVersion, ct);
            }
            catch
            {
                // Preserve the original creation failure.
            }

            System.Runtime.ExceptionServices.ExceptionDispatchInfo
                .Capture(outcome.CreationError).Throw();
        }
    }

    private sealed record ProcessOutcome(int AttemptNumber, string Key, Exception? CreationError, byte[]? ExpectedRowVersion);

    private async Task<ProcessOutcome> ProcessCoreAsync(Guid invoiceGenerationId, CancellationToken ct)
    {
        // Per-attempt key (D6): derived from persisted attempts so a retry
        // after Failed never replays the failed attempt's completed key.
        int attemptNumber = await _db.InvoiceGenerationAttempts
            .IgnoreQueryFilters()
            .CountAsync(a => a.InvoiceGenerationId == invoiceGenerationId, ct) + 1;
        string key = BuildKey($"process:{invoiceGenerationId}:attempt:{attemptNumber}");

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        // IDEM-05: wait-and-replay (same pattern as
        // SupplierPaymentService.AllocatePaymentAsync). A concurrent same-key
        // caller waits for the winner and replays (AlreadyCompleted) instead
        // of being rejected with an InProgress exception; only a winner still
        // running after the wait window surfaces as InProgress (retryable).
        // IDEM-06/07: the retention-aware replay claim keeps the 7-day
        // DispatchToInvoiceRetention on this dispatch-derived key.
        IdempotencyClaimResult claim = await _idempotency.TryClaimOrReplayWithRetentionAsync(
            key, ComputeHash(invoiceGenerationId), DispatchToInvoiceRetention, cancellationToken: ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return new ProcessOutcome(attemptNumber, key, null, null);
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on invoice generation process (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is still processing this generation (IDEM-05); retry with the same key.");
        }

        var generation = await _db.InvoiceGenerations
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(g => g.Id == invoiceGenerationId, ct);
        if (generation is null)
        {
            throw new InvalidOperationException("InvoiceGeneration not found (FIN-027).");
        }

        _branchGuard.RequireAccess(generation.BranchId);

        if (generation.Status == InvoiceGenerationStatus.Succeeded)
        {
            // Terminal replay (e.g. consumer redelivery after success): no-op.
            await _idempotency.CompleteAsync(key, null, ct);
            await session.CommitAsync(ct);
            return new ProcessOutcome(attemptNumber, key, null, null);
        }

        if (generation.Status is not (InvoiceGenerationStatus.NotStarted
                or InvoiceGenerationStatus.AwaitingInvoice
                or InvoiceGenerationStatus.Failed))
        {
            throw new InvalidOperationException(
                $"InvoiceGeneration is already in {generation.Status} state; cannot reprocess (FIN-027).");
        }

        List<InvoiceGenerationLine> snapshot = await _db.InvoiceGenerationLines
            .IgnoreQueryFilters()
            .Where(l => l.InvoiceGenerationId == generation.Id)
            .OrderBy(l => l.SalesOrderLineId)
            .ToListAsync(ct);

        if (snapshot.Count == 0)
        {
            // D4/D11 legacy path: never invent qty/price; the row stays
            // AwaitingInvoice (flagged by FIN-039) and processing returns
            // normally so the consumer does not fail.
            if (generation.Status == InvoiceGenerationStatus.AwaitingInvoice)
            {
                await _idempotency.CompleteAsync(key, null, ct);
                await session.CommitAsync(ct);
                return new ProcessOutcome(attemptNumber, key, null, null);
            }

            generation.Status = InvoiceGenerationStatus.AwaitingInvoice;
            generation.UpdatedAt = DateTimeOffset.UtcNow;
            _db.InvoiceGenerationAttempts.Add(new InvoiceGenerationAttempt
            {
                Id = Guid.NewGuid(),
                InvoiceGenerationId = generation.Id,
                AttemptNumber = attemptNumber,
                Status = "Processed",
                OccurredAt = DateTimeOffset.UtcNow,
            });
            await _db.SaveChangesAsync(ct);

            await _audit.WriteAsync(
                actorType: "System",
                actorId: _currentUser.UserId?.ToString(),
                action: "InvoiceGenerationAwaitingInvoice",
                entityType: "InvoiceGeneration",
                entityId: generation.Id.ToString(),
                branchId: generation.BranchId.ToString(),
                detailsJson: null,
                ct);

            await _idempotency.CompleteAsync(key, null, ct);
            await session.CommitAsync(ct);
            return new ProcessOutcome(attemptNumber, key, null, null);
        }

        byte[]? expectedRowVersion = null;
        try
        {
            generation.Status = InvoiceGenerationStatus.Pending;
            generation.UpdatedAt = DateTimeOffset.UtcNow;
            expectedRowVersion = generation.RowVersion?.ToArray();
            await _db.SaveChangesAsync(ct);
            expectedRowVersion = generation.RowVersion?.ToArray();

            CustomerInvoice invoice = await BuildInvoiceAsync(generation, snapshot, ct);

            _db.CustomerInvoices.Add(invoice);
            generation.MarkSucceeded(invoice.Id);
            _db.InvoiceGenerationAttempts.Add(new InvoiceGenerationAttempt
            {
                Id = Guid.NewGuid(),
                InvoiceGenerationId = generation.Id,
                AttemptNumber = attemptNumber,
                Status = "Succeeded",
                OccurredAt = DateTimeOffset.UtcNow,
            });

            // MOD-15 conversion in the same TXN: the open-order reservation
            // becomes an outstanding receivable (FIN-020 INC3).
            if (invoice.TotalAmount > 0m)
            {
                if (_releaseCredit is null)
                {
                    throw new InvalidOperationException(
                        "Credit release service is not configured (MOD-15/FIN-020).");
                }

                var exposure = await _db.CustomerCreditExposures
                    .IgnoreQueryFilters()
                    .FirstOrDefaultAsync(x => x.CustomerId == generation.CustomerId, ct);
                if (exposure is not null)
                {
                    exposure.OutstandingInvoices += invoice.TotalAmount;
                    exposure.UpdatedAt = DateTimeOffset.UtcNow;
                }

                await _db.SaveChangesAsync(ct);
                await _releaseCredit.ReleaseAsync(
                    generation.CustomerId,
                    generation.SalesOrderId,
                    invoice.TotalAmount,
                    Guid.NewGuid(),
                    $"invoice:{generation.DispatchId}",
                    ct);
            }

            await _db.SaveChangesAsync(ct);

            await _outbox.EnqueueAsync(
                "InvoiceIssued",
                JsonSerializer.Serialize(new
                {
                    CustomerInvoiceId = invoice.Id,
                    invoice.InvoiceNumber,
                    invoice.DispatchId,
                    invoice.SalesOrderId,
                    invoice.BranchId,
                    invoice.CustomerId,
                    invoice.TotalAmount,
                    AttemptNumber = attemptNumber,
                }),
                version: 1,
                correlationId: generation.Id.ToString(),
                causationId: generation.DispatchId,
                branchId: generation.BranchId.ToString(),
                ct);

            await _audit.WriteAsync(
                actorType: "System",
                actorId: _currentUser.UserId?.ToString(),
                action: "InvoiceGenerationSucceeded",
                entityType: "InvoiceGeneration",
                entityId: generation.Id.ToString(),
                branchId: generation.BranchId.ToString(),
                detailsJson: JsonSerializer.Serialize(new { invoice.InvoiceNumber, CustomerInvoiceId = invoice.Id }),
                ct);

            await _idempotency.CompleteAsync(key, null, ct);
            await session.CommitAsync(ct);
            return new ProcessOutcome(attemptNumber, key, null, null);
        }
        catch (Exception ex)
        {
            // Session disposal rolls the creation TXN back; the wrapper
            // marks Failed in a fresh TXN (D6) and rethrows.
            return new ProcessOutcome(attemptNumber, key, ex, expectedRowVersion);
        }
    }

    /// <summary>
    /// FIN-020 INC3 (D6): persists Failed + a Failed attempt after the
    /// creation TXN rolled back. Never overwrites Succeeded/Skipped.
    /// </summary>
    private async Task MarkGenerationFailedAsync(
        Guid invoiceGenerationId, int attemptNumber, string key, string error, byte[]? expectedRowVersion, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        await using IDbSession failSession = await _sessionFactory.BeginAsync(ct);

        var generation = await _db.InvoiceGenerations
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(g => g.Id == invoiceGenerationId, ct);
        if (generation is null
            || generation.Status is InvoiceGenerationStatus.Succeeded or InvoiceGenerationStatus.Skipped
            || (expectedRowVersion is not null
                && (generation.RowVersion is null
                    || !expectedRowVersion.SequenceEqual(generation.RowVersion))))
        {
            // FIN-028: a rowversion mismatch means a concurrent attempt owns
            // the row now; never clobber its in-flight write with Failed.
            await failSession.CommitAsync(ct);
            return;
        }

        generation.Status = InvoiceGenerationStatus.Failed;
        generation.UpdatedAt = DateTimeOffset.UtcNow;
        string trimmedError = error.Length > 500 ? error[..500] : error;
        _db.InvoiceGenerationAttempts.Add(new InvoiceGenerationAttempt
        {
            Id = Guid.NewGuid(),
            InvoiceGenerationId = generation.Id,
            AttemptNumber = attemptNumber,
            Status = "Failed",
            Error = trimmedError,
            OccurredAt = DateTimeOffset.UtcNow,
        });
        await _db.SaveChangesAsync(ct);

        await _outbox.EnqueueAsync(
            "InvoiceGenerationFailed",
            JsonSerializer.Serialize(new
            {
                DispatchId = generation.DispatchId,
                CustomerId = generation.CustomerId,
                BranchId = generation.BranchId,
                AttemptNumber = attemptNumber,
                Error = trimmedError,
            }),
            version: 1,
            correlationId: generation.Id.ToString(),
            causationId: generation.DispatchId,
            branchId: generation.BranchId.ToString(),
            ct);

        await _audit.WriteAsync(
            actorType: "System",
            actorId: _currentUser.UserId?.ToString(),
            action: "InvoiceGenerationFailed",
            entityType: "InvoiceGeneration",
            entityId: generation.Id.ToString(),
            branchId: generation.BranchId.ToString(),
            detailsJson: JsonSerializer.Serialize(new { Error = trimmedError }),
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await failSession.CommitAsync(ct);
    }

    /// <summary>
    /// FIN-020 INC3: builds the CustomerInvoice from the dispatch snapshot
    /// at frozen SO prices (FIN-CALC-06/09). Discount prorated by dispatched
    /// qty; the final partial invoice absorbs the rounding remainder against
    /// the frozen SO line totals so Σ invoices = SO total exactly (D8).
    /// </summary>
    private async Task<CustomerInvoice> BuildInvoiceAsync(
        InvoiceGeneration generation,
        List<InvoiceGenerationLine> snapshot,
        CancellationToken ct)
    {
        if (_documentSequences is null)
        {
            throw new InvalidOperationException(
                "Document sequence service is not configured (FIN-020).");
        }

        string invoiceNumber = await _documentSequences.NextAsync(
            SequenceScope, SequencePrefix, SequencePadWidth, ct);

        DateTimeOffset invoiceDate = generation.DispatchedAt ?? generation.CreatedAt;

        // FIN-021/D5: due date from the customer's payment term; 30-day
        // fallback when no term is assigned (owner condition).
        int dueDays = 30;
        if (_customerQuery is not null)
        {
            CustomerDto? customer = await _customerQuery.GetCustomerAsync(generation.CustomerId, ct);
            dueDays = customer?.DueDays ?? 30;
        }

        var lines = new List<CustomerInvoiceLine>();
        foreach (InvoiceGenerationLine line in snapshot)
        {
            decimal gross = RoundMoney(line.Qty * line.UnitPrice);
            decimal discount;
            if (line.Discount == 0m)
            {
                discount = 0m;
            }
            else if (line.SalesOrderQty > 0m)
            {
                discount = RoundMoney(line.Discount * line.Qty / line.SalesOrderQty);
            }
            else
            {
                throw new InvalidOperationException(
                    $"Snapshot line {line.SalesOrderLineId} carries a discount without the frozen Sales Order quantity (FIN-020).");
            }

            decimal net = RoundMoney(gross - discount);
            decimal tax = RoundMoney(net * line.TaxRate / 100m);

            if (line.SalesOrderQty > 0m
                && await IsFinalDispatchForLineAsync(generation, line, ct))
            {
                (decimal priorNet, decimal priorTax) = await PriorInvoicedSumsAsync(line.SalesOrderLineId, ct);
                net += line.SalesOrderNetAmount - (priorNet + net);
                tax += line.SalesOrderTaxAmount - (priorTax + tax);
            }

            lines.Add(new CustomerInvoiceLine
            {
                Id = Guid.NewGuid(),
                SalesOrderLineId = line.SalesOrderLineId,
                ProductId = line.ProductId,
                Qty = line.Qty,
                UnitPrice = line.UnitPrice,
                Discount = discount,
                TaxRate = line.TaxRate,
                NetAmount = net,
                TaxAmount = tax,
                TotalAmount = net + tax,
            });
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        var invoice = new CustomerInvoice
        {
            Id = Guid.NewGuid(),
            InvoiceNumber = invoiceNumber,
            DispatchId = generation.DispatchId,
            SalesOrderId = generation.SalesOrderId,
            BranchId = generation.BranchId,
            CustomerId = generation.CustomerId,
            InvoiceDate = invoiceDate,
            DueDate = invoiceDate.AddDays(dueDays),
            Subtotal = lines.Sum(l => l.NetAmount),
            TaxAmount = lines.Sum(l => l.TaxAmount),
            ShippingAmount = 0m,
            TotalAmount = lines.Sum(l => l.TotalAmount),
            Status = CustomerInvoiceStatus.Issued,
            CreatedAt = now,
            UpdatedAt = now,
            Lines = lines,
        };
        foreach (CustomerInvoiceLine line in lines)
        {
            line.InvoiceId = invoice.Id;
        }

        return invoice;
    }

    private async Task<bool> IsFinalDispatchForLineAsync(
        InvoiceGeneration generation, InvoiceGenerationLine line, CancellationToken ct)
    {
        // Sum of quantities from OTHER generations (already invoiced) for this SO line
        decimal priorDispatched = await (
            from snapshotLine in _db.InvoiceGenerationLines.IgnoreQueryFilters()
            join gen in _db.InvoiceGenerations.IgnoreQueryFilters()
                on snapshotLine.InvoiceGenerationId equals gen.Id
            where gen.SalesOrderId == generation.SalesOrderId
                && gen.Id != generation.Id  // Exclude current generation
                && snapshotLine.SalesOrderLineId == line.SalesOrderLineId
            select snapshotLine.Qty).SumAsync(ct);

        // Current generation is final if prior dispatched + this generation's qty >= SO qty
        return priorDispatched + line.Qty >= line.SalesOrderQty;
    }

    private async Task<(decimal Net, decimal Tax)> PriorInvoicedSumsAsync(Guid salesOrderLineId, CancellationToken ct)
    {
        var sums = await (
            from invoiceLine in _db.CustomerInvoiceLines.IgnoreQueryFilters()
            join invoice in _db.CustomerInvoices.IgnoreQueryFilters()
                on invoiceLine.InvoiceId equals invoice.Id
            where invoiceLine.SalesOrderLineId == salesOrderLineId
                && invoice.Status != CustomerInvoiceStatus.Void
            group invoiceLine by invoiceLine.SalesOrderLineId into grouped
            select new { Net = grouped.Sum(l => l.NetAmount), Tax = grouped.Sum(l => l.TaxAmount) })
            .FirstOrDefaultAsync(ct);

        return sums is null ? (0m, 0m) : (sums.Net, sums.Tax);
    }

    private static decimal RoundMoney(decimal value) =>
        decimal.Round(value, 2, MidpointRounding.AwayFromZero);

    /// <summary>
    /// Manual retry of a Failed generation (FIN-038). Permission
    /// finance.invoice.generate (PLT-020). Idempotency key = dispatch id.
    /// </summary>
    public async Task RetryGenerationAsync(Guid dispatchId, CancellationToken ct = default)
    {
        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey($"retry:{dispatchId}");
        string hash = ComputeHash(dispatchId);

        // IDEM-05: wait-and-replay, as in ProcessGenerationAsync.
        // IDEM-06/07: retention-aware replay claim keeps the 7-day
        // DispatchToInvoiceRetention on this dispatch-derived key.
        IdempotencyClaimResult claim = await _idempotency.TryClaimOrReplayWithRetentionAsync(
            key, hash, DispatchToInvoiceRetention, cancellationToken: ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on invoice generation retry (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is still retrying this dispatch (IDEM-05); retry with the same key.");
        }

        var generation = await _db.InvoiceGenerations
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(g => g.DispatchId == dispatchId, ct);
        if (generation is null)
        {
            throw new InvalidOperationException("InvoiceGeneration not found for retry (FIN-038).");
        }

        _branchGuard.RequireAccess(generation.BranchId);

        if (!(await _permissionResolver.HasPermissionAsync(
                _currentUser.UserId ?? Guid.Empty, PermissionCodes.FinanceInvoiceGenerate, ct)))
        {
            throw new InvalidOperationException(
                $"User {_currentUser.UserId} lacks permission {PermissionCodes.FinanceInvoiceGenerate} (FIN-038).");
        }

        if (generation.Status != InvoiceGenerationStatus.Failed)
        {
            throw new InvalidOperationException(
                $"Only Failed generations can be retried; current status is {generation.Status} (FIN-038).");
        }

        // Reset to NotStarted so ProcessGenerationAsync can reprocess it
        generation.Status = InvoiceGenerationStatus.NotStarted;
        generation.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);

        await ProcessGenerationAsync(generation.Id, ct);
        await session.CommitAsync(ct);
    }

    /// <summary>
    /// Marks a generation as Skipped (FIN-029a). Requires reason code + comment.
    /// Skipped is terminal by default in P1.
    /// </summary>
    public async Task SkipGenerationAsync(
        Guid dispatchId,
        string skipReason,
        string skipComment,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(skipReason))
        {
            throw new ArgumentException("Skip reason is required (FIN-029a).", nameof(skipReason));
        }
        if (string.IsNullOrWhiteSpace(skipComment))
        {
            throw new ArgumentException("Skip comment is required (FIN-029a).", nameof(skipComment));
        }

        await using IDbSession session = await _sessionFactory.BeginAsync(ct);

        string key = BuildKey($"skip:{dispatchId}");

        IdempotencyClaimResult claim = await _idempotency.TryClaimWithRetentionAsync(
            key, ComputeHash(dispatchId, skipReason), DispatchToInvoiceRetention, ct);
        switch (claim.Status)
        {
            case IdempotencyClaimStatus.AlreadyCompleted:
                await session.CommitAsync(ct);
                return;
            case IdempotencyClaimStatus.PayloadMismatch:
                throw new InvalidOperationException("Idempotency payload mismatch on invoice generation skip (IDEM-04).");
            case IdempotencyClaimStatus.InProgress:
                throw new InvalidOperationException("A concurrent request is already skipping this dispatch (IDEM-05).");
        }

        var generation = await _db.InvoiceGenerations
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(g => g.DispatchId == dispatchId, ct);
        if (generation is null)
        {
            throw new InvalidOperationException("InvoiceGeneration not found for skip (FIN-029a).");
        }

        _branchGuard.RequireAccess(generation.BranchId);

        if (!(await _permissionResolver.HasPermissionAsync(
                _currentUser.UserId ?? Guid.Empty, PermissionCodes.FinanceInvoiceSkip, ct)))
        {
            throw new InvalidOperationException(
                $"User {_currentUser.UserId} lacks permission {PermissionCodes.FinanceInvoiceSkip} (FIN-029a).");
        }

        if (generation.Status == InvoiceGenerationStatus.Succeeded)
        {
            throw new InvalidOperationException(
                "Cannot skip a Succeeded invoice generation; it already has a linked CustomerInvoice (FIN-029a).");
        }

        generation.Status = InvoiceGenerationStatus.Skipped;
        generation.SkipReason = skipReason.Trim();
        generation.SkipComment = skipComment.Trim();
        generation.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);

        await _audit.WriteAsync(
            actorType: "User",
            actorId: _currentUser.UserId?.ToString(),
            action: "InvoiceGenerationSkipped",
            entityType: "InvoiceGeneration",
            entityId: generation.Id.ToString(),
            branchId: generation.BranchId.ToString(),
            detailsJson: null,
            ct);

        await _idempotency.CompleteAsync(key, null, ct);
        await session.CommitAsync(ct);
    }

    private string BuildKey(string idempotencyKey)
    {
        string userId = _currentUser.UserId?.ToString() ?? "system";
        return $"invoice-generation:{userId}:{idempotencyKey}";
    }

    private static Guid DeriveGenerationId(string key)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        var hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(key));
        return new Guid(hash.AsSpan(0, 16));
    }

    private static string ComputeHash(params object?[] values)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var v in values)
        {
            sb.Append(v ?? string.Empty);
            sb.Append('|');
        }
        using var sha = System.Security.Cryptography.SHA256.Create();
        var hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash);
    }
}
