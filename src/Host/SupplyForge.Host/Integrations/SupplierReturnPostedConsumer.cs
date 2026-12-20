using System.Text.Json;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.Integrations.Infrastructure.Outbox;
using SupplyForge.PlatformCore.Infrastructure.Security;

namespace SupplyForge.Host.Integrations;

/// <summary>
/// INB-042: Outbox consumer for <c>SupplierReturnPosted</c> events (published
/// by Inbound when a supplier return ships). Records that Finance expects a
/// supplier credit/debit note (see <see cref="SupplierReturnExpectationService"/>).
/// <para>
/// The dispatcher runs in a background DI scope with no HTTP user, so the
/// branch scope defaults to fail-closed (<c>NoBranchScope</c>). This consumer
/// runs as a system operation (MOD-1 / Q-E option a): it sets the system scope
/// for its own scope lifetime, then re-checks branch access via the service's
/// branch guard. Idempotent (OUT-02 / IDEM-03): duplicate delivery is a no-op.
/// </para>
/// </summary>
public sealed class SupplierReturnPostedConsumer : IOutboxConsumer
{
    private readonly SupplierReturnExpectationService _expectationService;
    private readonly BranchScopeHolder _branchScopeHolder;

    public string EventType => "SupplierReturnPosted";

    public SupplierReturnPostedConsumer(
        SupplierReturnExpectationService expectationService,
        BranchScopeHolder branchScopeHolder)
    {
        _expectationService = expectationService;
        _branchScopeHolder = branchScopeHolder;
    }

    public async Task HandleAsync(
        OutboxEventEnvelope envelope,
        CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.Deserialize<SupplierReturnPostedPayload>(
            envelope.Payload, JsonOptions)
            ?? throw new InvalidOperationException("Unable to deserialize SupplierReturnPosted payload.");

        // Background/system operation: no HTTP user. Run with system scope so the
        // Finance DbContext write-scope check passes; the service still enforces
        // branch access explicitly (BRN-010).
        _branchScopeHolder.Scope = SystemBranchScope.Create();

        await _expectationService.ExpectNoteAsync(
            supplierReturnId: payload.SupplierReturnId,
            supplierId: payload.SupplierId,
            branchId: payload.BranchId,
            warehouseId: payload.WarehouseId,
            shippedAt: payload.ShippedAt,
            correlationId: envelope.CorrelationId,
            ct: cancellationToken);
    }

    private sealed class SupplierReturnPostedPayload
    {
        public Guid SupplierReturnId { get; set; }
        public Guid SupplierId { get; set; }
        public Guid BranchId { get; set; }
        public Guid WarehouseId { get; set; }
        public DateTimeOffset ShippedAt { get; set; }
    }

    // The Inbound publisher emits camelCase property names (anonymous object
    // members named `supplierReturnId`, etc.); deserialize case-insensitively so
    // the PascalCase DTO binds. Without this the payload silently deserializes to
    // empty Guids (contract test INB_042_PublisherPayload_DeserializesIntoConsumerDto).
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };
}