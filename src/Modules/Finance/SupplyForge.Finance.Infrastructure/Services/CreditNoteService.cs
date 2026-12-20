using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;

namespace SupplyForge.Finance.Infrastructure.Services;

/// <summary>
/// FIN-007 (P1B): Supplier credit/debit note service.
/// Creates credit notes (reduce payable) and debit notes (increase payable)
/// linked to a supplier invoice. Enforces valid state transitions, the
/// credit-note cap (FIN-CALC-13: credit notes ≤ original invoice total),
/// permission checks, branch isolation, and audit. Runs in one ambient
/// transaction. Finance owns this table — no cross-module table access.
/// </summary>
public sealed class CreditNoteService
{
    private readonly FinanceDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IPermissionResolver _permissionResolver;
    private readonly ICorrelationIdProvider _correlationIdProvider;
    private readonly IDbSessionFactory _sessionFactory;
    private readonly IBranchGuard _branchGuard;
    private readonly IAuditWriter _audit;

    public CreditNoteService(
        FinanceDbContext db,
        ICurrentUser currentUser,
        IPermissionResolver permissionResolver,
        ICorrelationIdProvider correlationIdProvider,
        IDbSessionFactory sessionFactory,
        IBranchGuard branchGuard,
        IAuditWriter audit)
    {
        _db = db;
        _currentUser = currentUser;
        _permissionResolver = permissionResolver;
        _correlationIdProvider = correlationIdProvider;
        _sessionFactory = sessionFactory;
        _branchGuard = branchGuard;
        _audit = audit;
    }

    /// <summary>
    /// Creates a credit/debit note in Draft status.
    /// </summary>
    public async Task<CreditNote> CreateCreditNoteAsync(
        Guid supplierId,
        Guid branchId,
        CreditNoteType type,
        decimal amount,
        string reason,
        string noteNumber,
        DateTimeOffset? noteDate = null,
        CancellationToken cancellationToken = default)
    {
        if (amount <= 0)
            throw new ArgumentException("Credit/debit note amount must be positive.", nameof(amount));
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("Reason is required.", nameof(reason));
        if (string.IsNullOrWhiteSpace(noteNumber))
            throw new ArgumentException("Note number is required.", nameof(noteNumber));

        _branchGuard.RequireAccess(branchId);

        if (!await _permissionResolver.HasPermissionAsync(
                _currentUser.UserId ?? Guid.Empty,
                PermissionCodes.FinanceCreditNoteCreate,
                cancellationToken))
        {
            throw new InvalidOperationException($"Missing permission {PermissionCodes.FinanceCreditNoteCreate}.");
        }

        var note = new CreditNote
        {
            Id = Guid.NewGuid(),
            SupplierId = supplierId,
            NoteNumber = noteNumber,
            NoteDate = noteDate ?? DateTimeOffset.UtcNow,
            Type = type,
            Amount = amount,
            Reason = reason,
            BranchId = branchId,
            Status = CreditNoteStatus.Draft,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        };

        await using var session = await _sessionFactory.BeginAsync(cancellationToken);

        try
        {
            _db.CreditNotes.Add(note);

            await _audit.WriteAsync(
                "User", _currentUser.UserId?.ToString(), "CreditNoteCreated",
                "CreditNote", note.Id.ToString(), branchId.ToString(),
                $"noteNumber: {noteNumber}; {type} {amount:C} for supplier {supplierId}; reason: {reason}", cancellationToken);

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

    /// <summary>
    /// Links a Draft credit/debit note to a supplier invoice and moves it to
    /// Issued status. Validates FIN-CALC-13: total credit notes against an
    /// invoice must not exceed the original invoice total.
    /// </summary>
    public async Task<CreditNote> ApplyToInvoiceAsync(
        Guid creditNoteId,
        Guid supplierInvoiceId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        await using var session = await _sessionFactory.BeginAsync(cancellationToken);

        try
        {
            var note = await _db.CreditNotes
                .FirstOrDefaultAsync(c => c.Id == creditNoteId, cancellationToken);

            if (note == null)
                throw new InvalidOperationException($"Credit note {creditNoteId} not found.");

            _branchGuard.RequireAccess(note.BranchId);

            if (note.Status != CreditNoteStatus.Draft)
                throw new InvalidOperationException(
                    $"Credit note {creditNoteId} is in {note.Status} status; only Draft notes can be applied.");

            if (!await _permissionResolver.HasPermissionAsync(
                    _currentUser.UserId ?? Guid.Empty,
                    PermissionCodes.FinanceCreditNoteApply,
                    cancellationToken))
            {
                throw new InvalidOperationException($"Missing permission {PermissionCodes.FinanceCreditNoteApply}.");
            }

            // Priority 2: acquire the per-invoice UPDLOCK BEFORE reading the invoice,
            // so the RowVersion read here is the fresh post-lock value (otherwise the
            // invoice would be loaded before the lock and the later UPDATE would hit a
            // stale concurrency token). Held until the ambient transaction ends.
            await AcquireInvoiceLockAsync(supplierInvoiceId, cancellationToken);

            var invoice = await _db.SupplierInvoices
                .FirstOrDefaultAsync(i => i.Id == supplierInvoiceId, cancellationToken);

            if (invoice == null)
                throw new InvalidOperationException($"Supplier invoice {supplierInvoiceId} not found.");

            _branchGuard.RequireAccess(invoice.BranchId);

            if (note.BranchId != invoice.BranchId)
                throw new InvalidOperationException(
                    $"Credit note branch {note.BranchId} does not match invoice branch {invoice.BranchId}.");

            // FIN-CALC-13: credit notes against an invoice ≤ original invoice total.
            // Sum existing applied/issued credit notes (minus debits) on this invoice.
            var existingCredits = await _db.CreditNotes
                .Where(c => c.SupplierInvoiceId == supplierInvoiceId
                         && (c.Status == CreditNoteStatus.Issued || c.Status == CreditNoteStatus.Applied))
                .SumAsync(c => c.Type == CreditNoteType.Credit ? c.Amount : -c.Amount, cancellationToken);

            var netNewAmount = note.Type == CreditNoteType.Credit ? note.Amount : -note.Amount;
            var projectedTotal = existingCredits + netNewAmount;

            if (projectedTotal > invoice.TotalAmount)
                throw new InvalidOperationException(
                    $"Credit notes against invoice {supplierInvoiceId} would exceed the original invoice total " +
                    $"({invoice.TotalAmount:C}). Projected: {projectedTotal:C}.");

            note.SupplierInvoiceId = supplierInvoiceId;
            note.Status = CreditNoteStatus.Issued;
            note.UpdatedAt = DateTimeOffset.UtcNow;

            // Advance the invoice RowVersion too — a credit note changes the open
            // payable balance, so the invoice's optimistic concurrency token must move
            // (the UPDLOCK is the primary serializer; this is the backstop).
            invoice.UpdatedAt = DateTimeOffset.UtcNow;

            await _audit.WriteAsync(
                "User", _currentUser.UserId?.ToString(), "CreditNoteApplied",
                "CreditNote", creditNoteId.ToString(), note.BranchId.ToString(),
                $"Applied to invoice {supplierInvoiceId}; type: {note.Type}; amount: {note.Amount:C}; reason: {reason ?? string.Empty}",
                cancellationToken);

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

    /// <summary>
    /// Voids an issued credit/debit note. Voided notes no longer count
    /// toward the invoice payable cap. Voiding an already-voided note is a
    /// no-op (idempotent).
    /// </summary>
    public async Task<CreditNote> VoidCreditNoteAsync(
        Guid creditNoteId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        await using var session = await _sessionFactory.BeginAsync(cancellationToken);

        try
        {
            var note = await _db.CreditNotes
                .FirstOrDefaultAsync(c => c.Id == creditNoteId, cancellationToken);

            if (note == null)
                throw new InvalidOperationException($"Credit note {creditNoteId} not found.");

            _branchGuard.RequireAccess(note.BranchId);

            if (note.Status == CreditNoteStatus.Voided)
                return note; // Idempotent: already voided

            if (note.Status != CreditNoteStatus.Issued)
                throw new InvalidOperationException(
                    $"Credit note {creditNoteId} is in {note.Status} status; only Issued notes can be voided.");

            if (!await _permissionResolver.HasPermissionAsync(
                    _currentUser.UserId ?? Guid.Empty,
                    PermissionCodes.FinanceCreditNoteVoid,
                    cancellationToken))
            {
                throw new InvalidOperationException($"Missing permission {PermissionCodes.FinanceCreditNoteVoid}.");
            }

            // Priority 2: voiding a credit note restores the invoice's open payable
            // balance — serialize with concurrent allocations / credit-note applies.
            if (note.SupplierInvoiceId is { } invoiceId)
            {
                await AcquireInvoiceLockAsync(invoiceId, cancellationToken);

                // Advance the invoice RowVersion backstop (voiding changes open balance).
                var invoice = await _db.SupplierInvoices
                    .FirstOrDefaultAsync(i => i.Id == invoiceId, cancellationToken);
                if (invoice != null)
                    invoice.UpdatedAt = DateTimeOffset.UtcNow;
            }

            note.Status = CreditNoteStatus.Voided;
            note.UpdatedAt = DateTimeOffset.UtcNow;

            await _audit.WriteAsync(
                "User", _currentUser.UserId?.ToString(), "CreditNoteVoided",
                "CreditNote", creditNoteId.ToString(), note.BranchId.ToString(),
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

    /// <summary>
    /// Priority 2: pessimistic per-invoice serialization shared with payment
    /// allocation/reversal. Takes a UPDLOCK+ROWLOCK on the invoice row so a
    /// credit-note apply/void cannot interleave with a concurrent allocation that
    /// changes the same open payable balance. Held until the ambient transaction ends.
    /// </summary>
    private async Task AcquireInvoiceLockAsync(Guid invoiceId, CancellationToken cancellationToken)
    {
        // The InMemory provider (unit tests) has no row locks; only a relational
        // provider supports UPDLOCK.
        if (!_db.Database.IsRelational())
            return;

        await _db.Database.ExecuteSqlRawAsync(
            "SELECT Id FROM [finance].[SupplierInvoice] WITH (UPDLOCK, ROWLOCK) WHERE Id = {0}",
            invoiceId);
    }
}
