using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;

namespace SupplyForge.Finance.Infrastructure.Services;

/// <summary>
/// FIN-025 (P1B): Customer credit note service (AR mirror of the AP
/// <see cref="CreditNoteService"/> from FIN-007). Creates credit notes in
/// Draft status linked to a <see cref="CustomerInvoice"/> (branch derived
/// from the invoice), and applies them under a per-invoice UPDLOCK:
/// FIN-CALC-13 (cumulative credit notes per invoice ≤ original invoice
/// total), over-open-balance notes on unpaid invoices rejected whole
/// (nothing persisted — owner decision 2026-12-15, INC4 pattern), exposure
/// <see cref="CustomerCreditExposure.OutstandingInvoices"/> decremented in
/// the same TXN when applied to an unpaid balance, and — on a Paid invoice —
/// recorded as customer credit with exposure untouched. When payments +
/// credit notes cover the total the invoice becomes Paid (owner amendment
/// 2026-12-15, forward-only FIN-022, via
/// <see cref="CustomerInvoice.StatusAfterCoverage"/>). Voiding an Applied
/// note is blocked when it would reopen a Paid invoice (Register
/// 2026-12-15). Permission constants finance.creditnote.create/apply/void
/// are shared with the AP service. IDEM-01..06 scoped keys on create/apply;
/// void is state-idempotent (AP pattern).
/// </summary>
public sealed class CustomerCreditNoteService
{
    private readonly FinanceDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IPermissionResolver _permissionResolver;
    private readonly ICorrelationIdProvider _correlationIdProvider;
    private readonly IDbSessionFactory _sessionFactory;
    private readonly IBranchGuard _branchGuard;
    private readonly IAuditWriter _audit;
    private readonly IIdempotencyStore _idempotency;

    public CustomerCreditNoteService(
        FinanceDbContext db,
        ICurrentUser currentUser,
        IPermissionResolver permissionResolver,
        ICorrelationIdProvider correlationIdProvider,
        IDbSessionFactory sessionFactory,
        IBranchGuard branchGuard,
        IAuditWriter audit,
        IIdempotencyStore idempotency)
    {
        _db = db;
        _currentUser = currentUser;
        _permissionResolver = permissionResolver;
        _correlationIdProvider = correlationIdProvider;
        _sessionFactory = sessionFactory;
        _branchGuard = branchGuard;
        _audit = audit;
        _idempotency = idempotency;
    }

    /// <summary>FIN-025: create a credit note in Draft status against an invoice.</summary>
    public async Task<CustomerCreditNote> CreateCreditNoteAsync(
        Guid customerInvoiceId,
        string noteNumber,
        decimal amount,
        string reason,
        DateTimeOffset? noteDate = null,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        if (amount <= 0)
            throw new ArgumentException("Credit note amount must be positive.", nameof(amount));
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("Reason is required.", nameof(reason));
        if (string.IsNullOrWhiteSpace(noteNumber))
            throw new ArgumentException("Note number is required.", nameof(noteNumber));

        var invoiceAuth = await _db.CustomerInvoices
            .AsNoTracking()
            .FirstOrDefaultAsync(i => i.Id == customerInvoiceId, cancellationToken)
            ?? throw new InvalidOperationException($"Customer invoice {customerInvoiceId} not found.");

        _branchGuard.RequireAccess(invoiceAuth.BranchId);

        if (invoiceAuth.Status is not (CustomerInvoiceStatus.Issued
                or CustomerInvoiceStatus.PartiallyPaid
                or CustomerInvoiceStatus.Paid))
        {
            throw new InvalidOperationException(
                $"Invoice {customerInvoiceId} is in {invoiceAuth.Status} status; credit notes require Issued, PartiallyPaid or Paid.");
        }

        if (!await _permissionResolver.HasPermissionAsync(
                _currentUser.UserId ?? Guid.Empty,
                PermissionCodes.FinanceCreditNoteCreate,
                cancellationToken))
        {
            throw new InvalidOperationException($"Missing permission {PermissionCodes.FinanceCreditNoteCreate}.");
        }

        string? claimKey = null;
        var payloadHash = ComputeHash(
            $"{customerInvoiceId}|{noteNumber}|{amount}|{reason}|{noteDate}");
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            claimKey = BuildKey("create", _currentUser.UserId, customerInvoiceId, idempotencyKey);
            var claim = await _idempotency.TryClaimOrReplayAsync(
                claimKey, payloadHash, cancellationToken: cancellationToken);
            switch (claim.Status)
            {
                case IdempotencyClaimStatus.AlreadyCompleted:
                    return await ReplayNoteAsync(claim.ResponseSnapshotJson, cancellationToken);
                case IdempotencyClaimStatus.PayloadMismatch:
                    throw new InvalidOperationException(
                        "Idempotency payload mismatch on customer credit note creation (IDEM-04).");
                case IdempotencyClaimStatus.InProgress:
                    throw new InvalidOperationException(
                        "A concurrent request is still creating this credit note (IDEM-05); retry with the same key.");
            }
        }

        IDbSession session;
        try
        {
            session = await _sessionFactory.BeginAsync(cancellationToken);
        }
        catch
        {
            if (claimKey != null)
                await _idempotency.ReleaseAsync(claimKey, cancellationToken);
            throw;
        }

        try
        {
            var duplicate = await _db.CustomerCreditNotes
                .IgnoreQueryFilters()
                .AnyAsync(
                    n => n.CustomerId == invoiceAuth.CustomerId && n.NoteNumber == noteNumber,
                    cancellationToken);
            if (duplicate)
            {
                throw new InvalidOperationException(
                    $"Credit note number {noteNumber} already exists for customer {invoiceAuth.CustomerId}.");
            }

            var note = new CustomerCreditNote
            {
                Id = Guid.NewGuid(),
                CustomerId = invoiceAuth.CustomerId,
                NoteNumber = noteNumber,
                NoteDate = noteDate ?? DateTimeOffset.UtcNow,
                Amount = amount,
                Reason = reason,
                CustomerInvoiceId = customerInvoiceId,
                BranchId = invoiceAuth.BranchId,
                Status = CustomerCreditNoteStatus.Draft,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                RowVersion = new byte[8],
            };
            _db.CustomerCreditNotes.Add(note);

            await _audit.WriteAsync(
                "User", _currentUser.UserId?.ToString(), "CustomerCreditNoteCreated",
                "CustomerCreditNote", note.Id.ToString(), note.BranchId.ToString(),
                $"noteNumber: {noteNumber}; credit {amount:C} for invoice {customerInvoiceId}; reason: {reason}",
                cancellationToken);

            await _db.SaveChangesAsync(cancellationToken);
            if (claimKey != null)
                await _idempotency.CompleteAsync(claimKey, note.Id.ToString(), cancellationToken);
            await session.CommitAsync(cancellationToken);

            return note;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            await session.RollbackAsync(cancellationToken);
            if (claimKey != null)
                await _idempotency.ReleaseAsync(claimKey, cancellationToken);
            throw new InvalidOperationException(
                $"Credit note number {noteNumber} already exists for customer {invoiceAuth.CustomerId}.", ex);
        }
        catch
        {
            await session.RollbackAsync(cancellationToken);
            if (claimKey != null)
                await _idempotency.ReleaseAsync(claimKey, cancellationToken);
            throw;
        }
    }

    /// <summary>
    /// FIN-025: apply a Draft credit note. Under the per-invoice UPDLOCK:
    /// FIN-CALC-13 cumulative cap, over-open-balance whole rejection on
    /// unpaid invoices, exposure decrement on unpaid balances, forward-only
    /// Paid flip via <see cref="CustomerInvoice.StatusAfterCoverage"/>.
    /// </summary>
    public async Task<CustomerCreditNote> ApplyCreditNoteAsync(
        Guid creditNoteId,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        var noteAuth = await _db.CustomerCreditNotes
            .AsNoTracking()
            .FirstOrDefaultAsync(n => n.Id == creditNoteId, cancellationToken)
            ?? throw new InvalidOperationException($"Customer credit note {creditNoteId} not found.");

        _branchGuard.RequireAccess(noteAuth.BranchId);

        if (!await _permissionResolver.HasPermissionAsync(
                _currentUser.UserId ?? Guid.Empty,
                PermissionCodes.FinanceCreditNoteApply,
                cancellationToken))
        {
            throw new InvalidOperationException($"Missing permission {PermissionCodes.FinanceCreditNoteApply}.");
        }

        string? claimKey = null;
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            claimKey = BuildKey("apply", _currentUser.UserId, creditNoteId, idempotencyKey);
            var claim = await _idempotency.TryClaimOrReplayAsync(
                claimKey, ComputeHash(creditNoteId.ToString()), cancellationToken: cancellationToken);
            switch (claim.Status)
            {
                case IdempotencyClaimStatus.AlreadyCompleted:
                    return await ReplayNoteAsync(claim.ResponseSnapshotJson, cancellationToken);
                case IdempotencyClaimStatus.PayloadMismatch:
                    throw new InvalidOperationException(
                        "Idempotency payload mismatch on customer credit note apply (IDEM-04).");
                case IdempotencyClaimStatus.InProgress:
                    throw new InvalidOperationException(
                        "A concurrent request is still applying this credit note (IDEM-05); retry with the same key.");
            }
        }

        IDbSession session;
        try
        {
            session = await _sessionFactory.BeginAsync(cancellationToken);
        }
        catch
        {
            if (claimKey != null)
                await _idempotency.ReleaseAsync(claimKey, cancellationToken);
            throw;
        }

        try
        {
            await AcquireInvoiceLockAsync(noteAuth.CustomerInvoiceId, cancellationToken);

            var note = await _db.CustomerCreditNotes
                .FirstOrDefaultAsync(n => n.Id == creditNoteId, cancellationToken)
                ?? throw new InvalidOperationException($"Customer credit note {creditNoteId} not found.");

            if (note.Status != CustomerCreditNoteStatus.Draft)
                throw new InvalidOperationException(
                    $"Credit note {creditNoteId} is in {note.Status} status; only Draft notes can be applied.");

            var invoice = await _db.CustomerInvoices
                .FirstOrDefaultAsync(i => i.Id == note.CustomerInvoiceId, cancellationToken)
                ?? throw new InvalidOperationException($"Customer invoice {note.CustomerInvoiceId} not found.");

            _branchGuard.RequireAccess(invoice.BranchId);

            if (invoice.Status is not (CustomerInvoiceStatus.Issued
                    or CustomerInvoiceStatus.PartiallyPaid
                    or CustomerInvoiceStatus.Paid))
            {
                throw new InvalidOperationException(
                    $"Invoice {invoice.Id} is in {invoice.Status} status; credit notes require Issued, PartiallyPaid or Paid.");
            }

            var allocatedTotal = await _db.CustomerPaymentAllocations
                .Where(a => a.CustomerInvoiceId == invoice.Id)
                .SumAsync(a => (decimal?)a.Amount, cancellationToken) ?? 0m;
            var creditedExisting = await _db.CustomerCreditNotes
                .Where(n => n.CustomerInvoiceId == invoice.Id
                         && n.Status == CustomerCreditNoteStatus.Applied)
                .SumAsync(n => (decimal?)n.Amount, cancellationToken) ?? 0m;

            var cumulativeAfter = creditedExisting + note.Amount;

            // FIN-CALC-13: cumulative credit notes ≤ original invoice total.
            if (cumulativeAfter > invoice.TotalAmount)
                throw new InvalidOperationException(
                    $"Credit notes against invoice {invoice.Id} would exceed the original invoice total " +
                    $"({invoice.TotalAmount:C}). Projected cumulative: {cumulativeAfter:C} (FIN-CALC-13).");

            var openBefore = invoice.OpenBalance(allocatedTotal, creditedExisting);

            // Owner decision 2026-12-15: on an unpaid invoice a note larger
            // than the open balance is rejected whole (nothing persisted).
            // On a Paid invoice the amount becomes customer credit instead
            // (Example B) and only the FIN-CALC-13 cap above applies.
            if (invoice.Status != CustomerInvoiceStatus.Paid && note.Amount > openBefore)
                throw new InvalidOperationException(
                    $"Credit note {note.Amount:C} exceeds open balance {openBefore:C} on invoice {invoice.Id}; rejected whole (FIN-CALC-14).");

            note.Status = CustomerCreditNoteStatus.Applied;
            note.UpdatedAt = DateTimeOffset.UtcNow;

            // Exposure: decrement only when an unpaid balance is reduced.
            // On a Paid invoice the note is customer credit — exposure was
            // already settled by the payments and must not move again.
            if (openBefore > 0m)
            {
                var exposure = await _db.CustomerCreditExposures
                    .IgnoreQueryFilters()
                    .FirstOrDefaultAsync(x => x.CustomerId == invoice.CustomerId, cancellationToken);
                if (exposure is not null)
                {
                    exposure.OutstandingInvoices -= note.Amount;
                    exposure.UpdatedAt = DateTimeOffset.UtcNow;
                }
            }

            // Forward-only status (owner amendment): Paid flip only via
            // StatusAfterCoverage; RowVersion advances as the backstop.
            var newStatus = invoice.StatusAfterCoverage(allocatedTotal, cumulativeAfter);
            var oldStatus = invoice.Status;
            invoice.Status = newStatus;
            invoice.UpdatedAt = DateTimeOffset.UtcNow;
            if (oldStatus != newStatus)
            {
                await _audit.WriteAsync(
                    "User", _currentUser.UserId?.ToString(), "CustomerInvoiceStatusTransition",
                    "CustomerInvoice", invoice.Id.ToString(), invoice.BranchId.ToString(),
                    $"{oldStatus} → {newStatus}; reason: Credit note applied", cancellationToken);
            }

            await _audit.WriteAsync(
                "User", _currentUser.UserId?.ToString(), "CustomerCreditNoteApplied",
                "CustomerCreditNote", creditNoteId.ToString(), note.BranchId.ToString(),
                $"Applied to invoice {invoice.Id}; amount: {note.Amount:C}; open balance before: {openBefore:C}",
                cancellationToken);

            await _db.SaveChangesAsync(cancellationToken);
            if (claimKey != null)
                await _idempotency.CompleteAsync(claimKey, note.Id.ToString(), cancellationToken);
            await session.CommitAsync(cancellationToken);

            return note;
        }
        catch (DbUpdateConcurrencyException ex)
        {
            await session.RollbackAsync(cancellationToken);
            if (claimKey != null)
                await _idempotency.ReleaseAsync(claimKey, cancellationToken);
            throw new InvalidOperationException(
                $"Credit note {creditNoteId} was modified concurrently; apply rejected (concurrency conflict).", ex);
        }
        catch
        {
            await session.RollbackAsync(cancellationToken);
            if (claimKey != null)
                await _idempotency.ReleaseAsync(claimKey, cancellationToken);
            throw;
        }
    }

    /// <summary>
    /// FIN-025: void a credit note. Draft notes void freely. Voiding an
    /// Applied note restores the open balance and (when the invoice is not
    /// Paid) the exposure in the same TXN — but is BLOCKED when it would
    /// reopen a Paid invoice (Register 2026-12-15, safest option).
    /// Already-voided is a no-op (state-idempotent, AP pattern).
    /// </summary>
    public async Task<CustomerCreditNote> VoidCreditNoteAsync(
        Guid creditNoteId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        var noteAuth = await _db.CustomerCreditNotes
            .AsNoTracking()
            .FirstOrDefaultAsync(n => n.Id == creditNoteId, cancellationToken)
            ?? throw new InvalidOperationException($"Customer credit note {creditNoteId} not found.");

        _branchGuard.RequireAccess(noteAuth.BranchId);

        if (!await _permissionResolver.HasPermissionAsync(
                _currentUser.UserId ?? Guid.Empty,
                PermissionCodes.FinanceCreditNoteVoid,
                cancellationToken))
        {
            throw new InvalidOperationException($"Missing permission {PermissionCodes.FinanceCreditNoteVoid}.");
        }

        await using var session = await _sessionFactory.BeginAsync(cancellationToken);

        try
        {
            var note = await _db.CustomerCreditNotes
                .FirstOrDefaultAsync(n => n.Id == creditNoteId, cancellationToken)
                ?? throw new InvalidOperationException($"Customer credit note {creditNoteId} not found.");

            if (note.Status == CustomerCreditNoteStatus.Voided)
                return note; // Idempotent: already voided

            if (note.Status == CustomerCreditNoteStatus.Applied)
            {
                await AcquireInvoiceLockAsync(note.CustomerInvoiceId, cancellationToken);

                var invoice = await _db.CustomerInvoices
                    .FirstOrDefaultAsync(i => i.Id == note.CustomerInvoiceId, cancellationToken)
                    ?? throw new InvalidOperationException($"Customer invoice {note.CustomerInvoiceId} not found.");

                var allocatedTotal = await _db.CustomerPaymentAllocations
                    .Where(a => a.CustomerInvoiceId == invoice.Id)
                    .SumAsync(a => (decimal?)a.Amount, cancellationToken) ?? 0m;
                var creditedApplied = await _db.CustomerCreditNotes
                    .Where(n => n.CustomerInvoiceId == invoice.Id
                             && n.Status == CustomerCreditNoteStatus.Applied)
                    .SumAsync(n => (decimal?)n.Amount, cancellationToken) ?? 0m;
                var balanceAfterVoid = invoice.OpenBalance(
                    allocatedTotal, creditedApplied - note.Amount);

                // Safest option (Register 2026-12-15): never reopen a Paid
                // invoice by voiding. Statuses move forward only (FIN-022);
                // issue a correcting note instead.
                if (invoice.Status == CustomerInvoiceStatus.Paid && balanceAfterVoid > 0m)
                {
                    throw new InvalidOperationException(
                        $"Voiding credit note {creditNoteId} would reopen paid invoice {invoice.Id} " +
                        $"(open balance {balanceAfterVoid:C}); void blocked (FIN-022 forward-only; Register 2026-12-15).");
                }

                // The note reduced exposure at apply time when the invoice
                // was unpaid; restore it now unless the invoice is Paid
                // (Paid case: apply took no exposure, so void takes none —
                // and the reopen case above is already blocked).
                if (invoice.Status != CustomerInvoiceStatus.Paid)
                {
                    var exposure = await _db.CustomerCreditExposures
                        .IgnoreQueryFilters()
                        .FirstOrDefaultAsync(x => x.CustomerId == invoice.CustomerId, cancellationToken);
                    if (exposure is not null)
                    {
                        exposure.OutstandingInvoices += note.Amount;
                        exposure.UpdatedAt = DateTimeOffset.UtcNow;
                    }
                }

                invoice.UpdatedAt = DateTimeOffset.UtcNow;
            }

            note.Status = CustomerCreditNoteStatus.Voided;
            note.UpdatedAt = DateTimeOffset.UtcNow;

            await _audit.WriteAsync(
                "User", _currentUser.UserId?.ToString(), "CustomerCreditNoteVoided",
                "CustomerCreditNote", creditNoteId.ToString(), note.BranchId.ToString(),
                $"Voided; reason: {reason ?? string.Empty}", cancellationToken);

            await _db.SaveChangesAsync(cancellationToken);
            await session.CommitAsync(cancellationToken);

            return note;
        }
        catch
        {
            await session.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private async Task AcquireInvoiceLockAsync(Guid invoiceId, CancellationToken cancellationToken)
    {
        if (!_db.Database.IsRelational())
            return;

        await _db.Database.ExecuteSqlRawAsync(
            "SELECT Id FROM [finance].[CustomerInvoice] WITH (UPDLOCK, ROWLOCK) WHERE Id = {0}",
            invoiceId);
    }

    private async Task<CustomerCreditNote> ReplayNoteAsync(
        string? snapshotJson, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(snapshotJson)
            && Guid.TryParse(snapshotJson, out var noteId))
        {
            var note = await _db.CustomerCreditNotes
                .AsNoTracking()
                .FirstOrDefaultAsync(n => n.Id == noteId, cancellationToken);
            if (note is not null)
                return note;
        }

        throw new InvalidOperationException(
            "Idempotency replay snapshot is missing or unreadable (IDEM-03); retry without replay risk by checking state first.");
    }

    private static string BuildKey(string operation, Guid? userId, Guid logicalId, string idempotencyKey) =>
        $"customer-credit-note-{operation}:{(userId?.ToString() ?? "anon")}:{logicalId}:{idempotencyKey}";

    private static string ComputeHash(string payload)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(bytes);
    }

    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is Microsoft.Data.SqlClient.SqlException sql
        && sql.Number is 2627 or 2601;
}
