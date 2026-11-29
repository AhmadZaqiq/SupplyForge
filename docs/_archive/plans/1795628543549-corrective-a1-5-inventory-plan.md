# Corrective Plan for A1-5 Inventory Module (Increment 2)

## Context
This plan addresses audit findings from the A1-5 Increment 2 implementation (StockMovementPoster, IWarehouseBranchResolver, idempotency, integration tests). The implementation is functional (15/15 tests pass, build succeeds) but has architectural gaps.

---

## Issues and Fixes

### 1. Idempotency: Remove Unused `FailAsync` (High Priority)

**Problem**: 
- `IIdempotencyStore` declares `FailAsync(key, ct)` but it's never called (verified by grep across entire src/)
- Only `StockMovementPoster` uses `IIdempotencyStore`, calling only `TryClaimAsync` and `CompleteAsync`
- `PlatformSharedServices.EvaluateClaim` treats "Failed" as "InProgress", making `FailAsync` useless
- PRD mandates ambient transactions (MOD-TXN-01, ADR-003) where failed attempts roll back the idempotency claim automatically
- Interface contract violates LSP/DIP by promising unused functionality

**Fix**:
1. Remove `FailAsync` from `IIdempotencyStore` (`src/Shared/SupplyForge.Shared/Idempotency/IIdempotencyStore.cs`)
2. Remove `FailAsync` implementation from `PlatformSharedServices` (`src/Modules/PlatformCore/SupplyForge.PlatformCore.Infrastructure/Services/PlatformSharedServices.cs`)
3. Add XML comment to `TryClaimAsync` explaining ambient transaction rollback semantics
4. Add comment to `EvaluateClaim` clarifying "Failed" status is obsolete (not expected under ambient TXN model)

**Rationale**: 
- Cleaner interface (ISP)
- Matches PRD's synchronous orchestration model
- No consumer uses `FailAsync`
- Ambient transaction rollback is the authoritative mechanism per MOD-TXN-01/04

---

### 2. Add Ambient Transaction Idempotency Rollback Test (High Priority)

**Problem**: No test verifies that idempotency claim + inventory writes roll back together under `AmbientDbSession`.

**Fix**: Add new test `IDEM_06_Idempotency_AmbientTransactionRollback_RemovesClaimAndWrites` to `tests/Inventory.IntegrationTests/StockMovementPostingTests.cs`:

```csharp
[Fact]
public async Task IDEM_06_Idempotency_AmbientTransactionRollback_RemovesClaimAndWrites()
{
    // Arrange: use AmbientDbSessionFactory joining InventoryDbContext + PlatformCoreDbContext
    await using var scope = _services.CreateScope();
    var sessionFactory = scope.ServiceProvider.GetRequiredService<IDbSessionFactory>();
    var poster = scope.ServiceProvider.GetRequiredService<StockMovementPoster>();
    
    var holder = scope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
    holder.Scope = SystemBranchScope.Create();

    // Act: Begin session, post VALID movement (completes inside session), then rollback session
    await using (var session = await sessionFactory.BeginAsync())
    {
        var movement = CreateMovement(_productId, _warehouse1Id, _location1Id, 25);
        
        await poster.PostAsync(movement, "ambient-idem-1", "ambient-hash-1");
        
        await session.RollbackAsync(); // Should rollback everything including idempotency claim
    }

    // Assert: Use FRESH contexts to avoid change tracker interference
    await using var checkInventoryDb = new InventoryDbContext(
        ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
    await using var checkPlatformCoreDb = new PlatformCoreDbContext(
        ThrowawayDatabase.PlatformCore(_dbName));

    var balance = await checkInventoryDb.StockBalances
        .FirstOrDefaultAsync(b => b.ProductId == _productId && b.WarehouseId == _warehouse1Id && b.LocationId == _location1Id);
    Assert.Null(balance);

    var movements = await checkInventoryDb.StockMovements.Where(m => m.ProductId == _productId).ToListAsync();
    Assert.Empty(movements);

    var idempotencyKey = await checkPlatformCoreDb.IdempotencyKeys
        .FirstOrDefaultAsync(k => k.Key == "ambient-idem-1");
    Assert.Null(idempotencyKey);
}
```

**Key Design Points**:
- Uses a **valid** movement that completes `PostAsync` successfully (calls `CompleteAsync`)
- Explicit session rollback **after** completion verifies atomic rollback of the entire business operation
- Uses **fresh DbContext instances** for verification (matches `AmbientTransactionTests.MOD_TXN_05` pattern)
- Proves idempotency claim, StockMovement, and StockBalance all roll back together

**Rationale**:
- Verifies PRD requirement: "Rollback all; no partial balance" (4.5.4 table)
- Confirms ambient transaction atomicity across modules (MOD-TXN-01/04)
- Uses existing DI registration (`IDbSessionFactory` already registered in test setup)

---

### 3. Replace `ChangeTracker.Clear()` with Targeted Detachment (High Priority)

**Problem**: 
- `StockMovementPoster.PostAsync` calls `_db.ChangeTracker.Clear()` on retry (lines 72, 80)
- Clears ALL tracked entities in the DbContext, not just the failed attempt's entities
- In ambient transactions, multiple modules share the transaction but each has its own DbContext instance
- Within a single request, if `PostAsync` were called multiple times (batch), clearing tracker would detach previous operations' entities

**Fix**: In `src/Modules/Inventory/SupplyForge.Inventory.Infrastructure/StockMovementPoster.cs`:
1. Capture `movementId` and `balanceKey` **before the retry loop** (stable across retries)
2. Extract a private helper method `DetachFailedEntitiesAsync()` to avoid duplication
3. Replace both `ChangeTracker.Clear()` calls with targeted detachment of only the entities added/modified in the current attempt

```csharp
// Before retry loop, capture stable keys
var movementId = movement.MovementId;
var balanceKey = (movement.ProductId, movement.WarehouseId, movement.LocationId);

for (int attempt = 0; attempt < MaxRetries; attempt++)
{
    try
    {
        await PostInternalAsync(movement, ct);
        await _idempotency.CompleteAsync(idempotencyKey, null, ct);
        return;
    }
    catch (DbUpdateException ex) when (IsPrimaryKeyViolation(ex) && attempt < MaxRetries - 1)
    {
        await DetachFailedEntitiesAsync(movementId, balanceKey);
        await Task.Delay(Random.Shared.Next(10, 50), ct);
        continue;
    }
    catch (DbUpdateConcurrencyException) when (attempt < MaxRetries - 1)
    {
        await DetachFailedEntitiesAsync(movementId, balanceKey);
        await Task.Delay(Random.Shared.Next(10, 50), ct);
        continue;
    }
}

private async Task DetachFailedEntitiesAsync(Guid movementId, (Guid ProductId, Guid WarehouseId, Guid LocationId) balanceKey)
{
    var movementEntry = _db.ChangeTracker.Entries<StockMovement>()
        .FirstOrDefault(e => e.Entity.MovementId == movementId);
    if (movementEntry != null) movementEntry.State = EntityState.Detached;

    var balanceEntry = _db.ChangeTracker.Entries<StockBalance>()
        .FirstOrDefault(e => e.Entity.ProductId == balanceKey.ProductId 
                          && e.Entity.WarehouseId == balanceKey.WarehouseId 
                          && e.Entity.LocationId == balanceKey.LocationId);
    if (balanceEntry != null) balanceEntry.State = EntityState.Detached;
}
```

**Rationale**:
- Preserves other tracked entities in the same DbContext (e.g., from previous operations in a batch scenario)
- Follows EF Core guideline: "Do not attach two instances with the same key"
- Minimal, precise fix — no architectural change
- `StockMovement` is immutable (INSERT-only), so `MovementId` is stable
- `StockBalance` key is composite (ProductId, WarehouseId, LocationId)
- Helper method avoids duplicated logic across exception handlers
- Risk of detaching a previously-tracked balance is low: same balance modified twice in one request is a business logic error (should be aggregated)

---

### 4. Rename Misleading Test (Medium Priority)

**Problem**: Test `INV_NEG_ConcurrentNewBalance_OneWins` (line 402) expects all 10 concurrent inserts to succeed (balance = 10), but name implies only one wins.

**Fix**: 
1. Rename test to `INV_NEG_ConcurrentNewBalance_AllSucceedViaRetry`
2. Update comment to explain: HOLDLOCK serializes inserts; retry logic handles edge cases; final balance = sum of all movements (correct per INV-004)

**Rationale**:
- Test behavior is correct: no lost updates, no negative stock, balance = Σ movements
- Name was misleading; PRD requires "no double-reserve" (INV-021) and `on_hand ≥ 0` (INV-004) — both satisfied
- Tests must accurately represent requirements (NFR-051)

---

### 5. Fix Namespace/Folder Consistency (Low Priority)

**Problem**: 
- Contracts: Folder `Warehouse/` (singular) → Namespace `SupplyForge.MasterData.Contracts.Warehouses` (plural) — INCONSISTENT with `Location/` → `SupplyForge.MasterData.Contracts.Location` (both singular)
- Infrastructure: Folder `Warehouse/` (singular) → Namespace `SupplyForge.MasterData.Infrastructure.WarehouseResolver` — INCONSISTENT

**Fix**: Align both to singular convention matching `Location` pattern:
1. **Contracts**: Change namespace from `Warehouses` to `Warehouse` in `IWarehouseBranchResolver.cs` (folder already `Warehouse/`)
2. **Infrastructure**: Change namespace from `WarehouseResolver` to `Warehouse` in `WarehouseBranchResolver.cs` (folder already `Warehouse/`)
3. Update DI registration in `ServiceCollectionExtensions.cs` (line 178-179) to use new namespaces

**Files to Modify**:
- `src/Modules/MasterData/SupplyForge.MasterData.Contracts/Warehouse/IWarehouseBranchResolver.cs` — namespace line
- `src/Modules/MasterData/SupplyForge.MasterData.Infrastructure/Warehouse/WarehouseBranchResolver.cs` — namespace line
- `src/Host/SupplyForge.Host/ServiceCollectionExtensions.cs` — DI registration

**No folder renames needed** — folders already follow singular convention.

**Rationale**:
- Consistency with project conventions (`Location`, `Security` all use singular)
- Minimal change: only namespace declarations and DI registration
- No code logic changes

---

## Files to Modify

| File | Change Type | Description |
|------|-------------|-------------|
| `src/Shared/SupplyForge.Shared/Idempotency/IIdempotencyStore.cs` | **Modify** | Remove `FailAsync` method; add XML doc for ambient TXN rollback |
| `src/Modules/PlatformCore/SupplyForge.PlatformCore.Infrastructure/Services/PlatformSharedServices.cs` | **Modify** | Remove `FailAsync` implementation; add comment on obsolete "Failed" status |
| `src/Modules/Inventory/SupplyForge.Inventory.Infrastructure/StockMovementPoster.cs` | **Modify** | Replace `ChangeTracker.Clear()` with targeted detachment via helper method; capture keys before retry loop |
| `tests/Inventory.IntegrationTests/StockMovementPostingTests.cs` | **Modify** | Add `IDEM_06` ambient TXN test with fresh contexts; rename `INV_NEG_ConcurrentNewBalance_OneWins` → `INV_NEG_ConcurrentNewBalance_AllSucceedViaRetry` |
| `src/Modules/MasterData/SupplyForge.MasterData.Contracts/Warehouse/IWarehouseBranchResolver.cs` | **Modify** | Change namespace `Warehouses` → `Warehouse` |
| `src/Modules/MasterData/SupplyForge.MasterData.Infrastructure/Warehouse/WarehouseBranchResolver.cs` | **Modify** | Change namespace `WarehouseResolver` → `Warehouse` |
| `src/Host/SupplyForge.Host/ServiceCollectionExtensions.cs` | **Modify** | Update DI registration namespaces |

---

## Validation Plan

1. **Build**: `dotnet build` → 0 errors, 0 warnings
2. **Tests**: `dotnet test` → All tests pass (including new `IDEM_06`)
3. **Architecture Tests**: Must pass (20/20) — no layer violations
4. **Format**: `dotnet format --verify-no-changes` → Exit 0
5. **No modifications** to A1-4 uncommitted changes (verified by `git status`)

---

## Risks and Mitigations

| Risk | Likelihood | Impact | Mitigation |
|------|------------|--------|------------|
| Removing `FailAsync` breaks unknown consumer | Low | High | Grep confirms zero usages; interface in Shared kernel but only Inventory uses it |
| Targeted detachment misses edge case | Low | Medium | Keys captured before retry loop; both PK violation and concurrency paths covered; helper method ensures consistency |
| Ambient test fails due to test setup | Medium | Medium | Test uses existing DI registration; `IDbSessionFactory` already configured; fresh contexts for verification |
| Namespace changes break references | Low | Medium | Only DI registration and two implementation files reference these |

---

## Architectural Decisions

1. **Ambient transaction rollback is the authoritative idempotency failure mechanism** — aligns with PRD MOD-TXN-01/04, ADR-003
2. **Interface minimalism** — remove unused `FailAsync` (ISP, clean architecture)
3. **Targeted change tracking with helper method** — precise entity detachment respects shared DbContext in ambient transactions; avoids duplication
4. **Test accuracy** — test names must reflect actual verified behavior; fresh contexts for verification
5. **Singular namespace convention** — aligns with `Location`, `Security` patterns across project

---

## Out of Scope

- A1-4 uncommitted changes (branch scope, Q-C migration)
- Approval engine (ADR-007, blocked)
- Logo upload (ADR-011, blocked)
- WAC-07 reversal eligibility (OD-03, blocked)
- Any new features or P2/P3 items

---

## Implementation Order

1. Remove `FailAsync` from interface and implementation
2. Fix `ChangeTracker.Clear()` in `StockMovementPoster` with helper method
3. Add `IDEM_06` ambient transaction test with fresh verification contexts
4. Rename concurrent insert test
5. Fix namespace declarations and DI registration for Warehouse consistency
6. Run full validation (build, test, architecture, format)