using System.Security.Cryptography;
using System.Text;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Sales.Contracts;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Outbox;
using SupplyForge.Shipping.Infrastructure.Data;

namespace SupplyForge.Shipping.Infrastructure;

/// <summary>
/// Command service for shipments (SHP-010…032). Every command runs inside one
/// ambient transaction (ADR-003, MOD-TXN-01): the shipment mutation, the
/// idempotency claim and the audit write commit or roll back together, and
/// cross-module effects go through contracts only (MOD-2) — the Sales status
/// advance (SHP-031) via <c>ISalesOrderStatusCommand</c>. Branch isolation is
/// enforced fail-closed (BRN-010…014): commands call
/// <see cref="IBranchGuard.RequireAccess"/> for the shipment's branch and the
/// DbContext filter hides out-of-scope rows.
/// <para>
/// Permission enforcement follows the Fulfillment pattern: HTTP policies gate
/// the endpoints (SEC-13); the system-driven consumer path (SHP-010) has no
/// HTTP user and relies on branch-scope + idempotency instead.
/// </para>
/// </summary>
public sealed partial class ShipmentService
{
    private readonly ShippingDbContext _db;
    private readonly IBranchGuard _branchGuard;
    private readonly ICurrentUser _currentUser;
    private readonly IIdempotencyStore _idempotency;
    private readonly IAuditWriter _audit;
    private readonly IDbSessionFactory _sessionFactory;
    private readonly IOutbox? _outbox;
    private readonly ISalesOrderStatusCommand? _salesStatus;
    private readonly ISalesOrderQuery? _salesQuery;
    private readonly TimeProvider _clock;

    public ShipmentService(
        ShippingDbContext db,
        IBranchGuard branchGuard,
        ICurrentUser currentUser,
        IIdempotencyStore idempotency,
        IAuditWriter audit,
        IDbSessionFactory sessionFactory,
        TimeProvider clock,
        IOutbox? outbox = null,
        ISalesOrderStatusCommand? salesStatus = null,
        ISalesOrderQuery? salesQuery = null)
    {
        _db = db;
        _branchGuard = branchGuard;
        _currentUser = currentUser;
        _idempotency = idempotency;
        _audit = audit;
        _sessionFactory = sessionFactory;
        _clock = clock;
        _outbox = outbox;
        _salesStatus = salesStatus;
        _salesQuery = salesQuery;
    }

    private string BuildKey(string commandType, string idempotencyKey)
    {
        string userId = _currentUser.UserId?.ToString() ?? "anonymous";
        return $"shipment:{commandType}:{userId}:{idempotencyKey}";
    }

    /// <summary>
    /// Derives a stable shipment id from the idempotency key so a replay
    /// returns the same id without a second insert (IDEM-03).
    /// </summary>
    private static Guid DeriveId(string key)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return new Guid(hash.AsSpan(0, 16));
    }

    private static string Hash(string input)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(input);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
