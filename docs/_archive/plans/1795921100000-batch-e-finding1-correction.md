# Batch E — Finding 1 Correction Plan (D-E4 compliance)

**Source of truth:** `.kilo/plans/1795920550359-batch-e-audit.md` (audit report)
**Goal:** Remove the direct `IntegrationsDbContext` query from the Host retry endpoint by extending `IOutboxQuery` with a minimal metadata lookup.

---

## Problem

`src/Host/SupplyForge.Host/Endpoints/OutboxEndpoints.cs:61-65` directly queries `integrations.OutboxMessages` via an injected `IntegrationsDbContext` to obtain `EventType` and `BranchId` for retry audit metadata. This violates D-E4 ("Host endpoints must NOT query IntegrationsDbContext directly"). The `IOutboxQuery` contract only exposes `GetDeadLetterAsync` (list), with no single-row metadata lookup.

## Design Decisions

| Decision | Rationale |
|----------|-----------|
| Return type `(string EventType, string? BranchId)?` (nullable ValueTuple) | Minimal, no new abstraction; returns null when no row matches, preserving the existing null-check behavior in the endpoint |
| Method name `GetOutboxMessageMetadataAsync` | Follows existing `GetDeadLetterAsync` async naming convention; "metadata" precisely describes EventType+BranchId |
| CancellationToken propagated | Consistent with `GetDeadLetterAsync` and project conventions |
| Method on `IOutboxQuery` (not `OutboxDispatcher`) | The query contract owns read-side access to `integrations.OutboxMessage`; dispatcher owns writes |
| No migration, no new DbSet, no new abstraction | Schema already has `EventType`/`BranchId` columns; minimal additive change |

## Files to Modify

### 1. `src/Modules/Integrations/SupplyForge.Integrations.Contracts/Outbox/IOutboxQuery.cs`

Add:
```csharp
/// <summary>
/// Retrieves minimal metadata (EventType, BranchId) for an outbox message by ID,
/// for retry audit enrichment. Returns null when no row matches.
/// </summary>
Task<(string EventType, string? BranchId)?> GetOutboxMessageMetadataAsync(
    Guid messageId, CancellationToken cancellationToken = default);
```

### 2. `src/Modules/Integrations/SupplyForge.Integrations.Infrastructure/Outbox/OutboxQuery.cs`

Add implementation:
```csharp
public async Task<(string EventType, string? BranchId)?> GetOutboxMessageMetadataAsync(
    Guid messageId, CancellationToken cancellationToken = default)
{
    return await _db.OutboxMessages
        .AsNoTracking()
        .Where(x => x.Id == messageId)
        .Select(x => new { x.EventType, x.BranchId })
        .Select(x => (x.EventType, x.BranchId))
        .FirstOrDefaultAsync(cancellationToken);
}
```

### 3. `src/Host/SupplyForge.Host/Endpoints/OutboxEndpoints.cs`

- Remove `IntegrationsDbContext integrations` parameter from the POST `/retry` endpoint
- Replace the direct `integrations.OutboxMessages ... FirstOrDefaultAsync(ct)` block with:
```csharp
var metadata = await query.GetOutboxMessageMetadataAsync(id, ct);
if (metadata is not null)
{
    var details = JsonSerializer.Serialize(new
    {
        messageId = id,
        eventType = metadata.Value.EventType,
        statusTransition = "DeadLetter -> Pending"
    });
    try
    {
        await audit.WriteAsync(
            "user", actorId.ToString(), "outbox.retry",
            "OutboxMessage", id.ToString(), metadata.Value.BranchId,
            details, ct);
    }
    catch (Exception ex)
    {
        var logger = loggerFactory.CreateLogger("SupplyForge.Host.Endpoints.OutboxEndpoints");
        logger.LogError(ex,
            "Outbox retry audit write failed for message {MessageId} ({EventType}). Retry succeeded; audit not atomic.", id, metadata.Value.EventType);
    }
}
```
- Remove `using Microsoft.EntityFrameworkCore;` and `using SupplyForge.Integrations.Infrastructure.Data;` if no longer referenced after the change
- Preserve: authorization, `Results.NotFound()` on retry failure, try/catch audit failure, `Results.Ok(new { id, status = "Pending" })`, concurrency semantics

## Files to Add Tests For

### `tests/PlatformCore.IntegrationTests/OutboxEndpointsTests.cs`

Add a test verifying `IOutboxQuery.GetOutboxMessageMetadataAsync`:
- Seed a DeadLetter row with known `EventType`/`BranchId`
- Call `query.GetOutboxMessageMetadataAsync(id)`
- Assert returned tuple matches seeded values
- Assert null for a non-existent ID

This verifies the metadata lookup works correctly through the query contract (not the dispatcher).

## Constraints Honored

- No redesign of the Outbox; only one method added to an existing contract/implementation
- No new abstractions or dependencies (ValueTuple, existing EF Core APIs only)
- No unrelated files modified
- All existing tests preserved unchanged
- No staging, commit, push, reset, or discard

## Validation Plan

- `dotnet build` full solution — 0 errors, 0 warnings
- `dotnet format SupplyForge.slnx --verify-no-changes` — clean
- `dotnet test tests/ArchitectureTests/` — endpoint coverage still passes (endpoint source unchanged structurally)
- `dotnet test ... --filter OutboxEndpointsTests` — all 15 existing tests + new metadata test pass
- `dotnet test ... --filter OutboxDispatcherTests` — regression 16/16 pass

## Open Questions (none blocking)

None. The design is fully determined by the audit finding and user constraints.
