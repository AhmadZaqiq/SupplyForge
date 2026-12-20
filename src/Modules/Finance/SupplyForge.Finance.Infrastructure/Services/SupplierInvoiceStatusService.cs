using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;

namespace SupplyForge.Finance.Infrastructure.Services;

/// <summary>
/// FIN-004 (P1B): Supplier invoice status lifecycle service.
/// Enforces valid state transitions, permission checks, branch isolation,
/// and audit for every status change. Runs in one ambient transaction.
/// Cross-module reads use public query contracts only; Finance owns this table.
/// </summary>
public sealed class SupplierInvoiceStatusService
{
    private readonly FinanceDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IPermissionResolver _permissionResolver;
    private readonly ICorrelationIdProvider _correlationIdProvider;
    private readonly IDbSessionFactory _sessionFactory;
    private readonly IBranchGuard _branchGuard;
    private readonly IAuditWriter _audit;

    public SupplierInvoiceStatusService(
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
    /// Transitions a supplier invoice from its current status to <paramref name="newStatus"/>.
    /// Validates the transition matrix, checks permissions and branch scope,
    /// writes an audit entry, and saves in one transaction.
    /// </summary>
    public async Task<SupplierInvoice> TransitionAsync(
        Guid invoiceId,
        SupplierInvoiceStatus newStatus,
        string? reason = null,
        bool overrideMismatch = false,
        CancellationToken cancellationToken = default)
    {
        await using var session = await _sessionFactory.BeginAsync(cancellationToken);

        try
        {
            var invoice = await _db.SupplierInvoices
                .FirstOrDefaultAsync(i => i.Id == invoiceId, cancellationToken);

            if (invoice == null)
                throw new InvalidOperationException($"Supplier invoice {invoiceId} not found.");

            _branchGuard.RequireAccess(invoice.BranchId);

            ValidateTransition(invoice.Status, newStatus, overrideMismatch, reason);

            var permission = RequiredPermission(invoice.Status, newStatus);
            if (!string.IsNullOrEmpty(permission) &&
                !await _permissionResolver.HasPermissionAsync(
                    _currentUser.UserId ?? Guid.Empty, permission, cancellationToken))
            {
                throw new InvalidOperationException($"Missing permission {permission}.");
            }

            var oldStatus = invoice.Status;
            invoice.Status = newStatus;
            invoice.UpdatedAt = DateTimeOffset.UtcNow;

            await _audit.WriteAsync(
                "User", _currentUser.UserId?.ToString(), "SupplierInvoiceStatusTransition",
                "SupplierInvoice", invoiceId.ToString(), invoice.BranchId.ToString(),
                $"{oldStatus} → {newStatus}; reason: {reason ?? string.Empty}", cancellationToken);

            await _db.SaveChangesAsync(cancellationToken);
            await session.CommitAsync(cancellationToken);

            return invoice;
        }
        catch
        {
            await session.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private static void ValidateTransition(
        SupplierInvoiceStatus current,
        SupplierInvoiceStatus next,
        bool overrideMismatch,
        string? reason)
    {
        var allowed = (current, next) switch
        {
            (SupplierInvoiceStatus.Draft, SupplierInvoiceStatus.Matched) => true,
            (SupplierInvoiceStatus.Draft, SupplierInvoiceStatus.Mismatch) => true,
            (SupplierInvoiceStatus.Matched, SupplierInvoiceStatus.Approved) => true,
            (SupplierInvoiceStatus.Matched, SupplierInvoiceStatus.Disputed) => true,
            (SupplierInvoiceStatus.Matched, SupplierInvoiceStatus.Cancelled) => true,
            (SupplierInvoiceStatus.Mismatch, SupplierInvoiceStatus.Approved) =>
                overrideMismatch && !string.IsNullOrWhiteSpace(reason),
            (SupplierInvoiceStatus.Approved, SupplierInvoiceStatus.PartiallyPaid) => true,
            (SupplierInvoiceStatus.Approved, SupplierInvoiceStatus.Paid) => true,
            (SupplierInvoiceStatus.Approved, SupplierInvoiceStatus.Cancelled) => true,
            (SupplierInvoiceStatus.PartiallyPaid, SupplierInvoiceStatus.Paid) => true,
            (SupplierInvoiceStatus.Disputed, SupplierInvoiceStatus.Matched) => true,
            (SupplierInvoiceStatus.Disputed, SupplierInvoiceStatus.Cancelled) => true,
            _ => false
        };

        if (!allowed)
            throw new InvalidOperationException($"Invalid status transition {current} → {next}.");

        if (current == SupplierInvoiceStatus.Mismatch && next == SupplierInvoiceStatus.Approved &&
            string.IsNullOrWhiteSpace(reason))
        {
            throw new InvalidOperationException("Mismatch approval requires a reason (FIN-005).");
        }
    }

    private static string RequiredPermission(SupplierInvoiceStatus current, SupplierInvoiceStatus next)
    {
        return next switch
        {
            SupplierInvoiceStatus.Approved => PermissionCodes.FinanceInvoiceApprove,
            SupplierInvoiceStatus.PartiallyPaid => PermissionCodes.FinancePaymentRecord,
            SupplierInvoiceStatus.Paid => PermissionCodes.FinancePaymentRecord,
            SupplierInvoiceStatus.Disputed => PermissionCodes.FinanceInvoiceDispute,
            SupplierInvoiceStatus.Cancelled => PermissionCodes.FinanceInvoiceCancel,
            _ => string.Empty
        };
    }
}
