using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Inbound.Domain;
using SupplyForge.Inbound.Infrastructure.Data;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Notifications;

namespace SupplyForge.Inbound.Infrastructure.Services;

/// <summary>
/// Domain service for expected deliveries (INB-001, INB-002).
/// Queries past-due open expected deliveries and raises buyer notifications
/// through the notification store (INB-002).
/// </summary>
public sealed class ExpectedDeliveryService
{
    private readonly InboundDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly INotificationStore _notificationStore;
    private readonly IBranchGuard _branchGuard;
    private readonly IAuditWriter _audit;

    public ExpectedDeliveryService(
        InboundDbContext db,
        ICurrentUser currentUser,
        INotificationStore notificationStore,
        IBranchGuard branchGuard,
        IAuditWriter audit)
    {
        _db = db;
        _currentUser = currentUser;
        _notificationStore = notificationStore;
        _branchGuard = branchGuard;
        _audit = audit;
    }

    /// <summary>
    /// Finds open expected deliveries whose <see cref="ExpectedDelivery.ExpectedDate"/>
    /// is in the past and raises a <c>ExpectedDeliveryPastDue</c> notification for
    /// each, so the buyer can be notified (INB-002). Returns the number of
    /// notifications raised.
    /// </summary>
    public async Task<int> CheckPastDueDeliveriesAsync(CancellationToken ct = default)
    {
        var pastDue = await _db.ExpectedDeliveries
            .Where(d => d.ExpectedDate < DateTimeOffset.UtcNow && d.Status == ExpectedDeliveryStatus.Open)
            .ToListAsync(ct);

        int notified = 0;
        foreach (var delivery in pastDue)
        {
            _branchGuard.RequireAccess(delivery.BranchId);

            await _notificationStore.RaiseAsync(
                notificationType: "ExpectedDeliveryPastDue",
                userId: null,
                branchId: delivery.BranchId.ToString(),
                title: "Expected delivery past due",
                body: $"Expected delivery {delivery.Id} for purchase order {delivery.PurchaseOrderId} " +
                      $"was expected on {delivery.ExpectedDate:O} but has not been received.",
                link: null,
                ct);

            await _audit.WriteAsync(
                actorType: "System",
                actorId: _currentUser.UserId?.ToString(),
                action: "ExpectedDeliveryPastDueNotified",
                entityType: "ExpectedDelivery",
                entityId: delivery.Id.ToString(),
                branchId: delivery.BranchId.ToString(),
                detailsJson: JsonSerializer.Serialize(new { expectedDate = delivery.ExpectedDate, purchaseOrderId = delivery.PurchaseOrderId }),
                ct);

            notified++;
        }

        return notified;
    }
}
