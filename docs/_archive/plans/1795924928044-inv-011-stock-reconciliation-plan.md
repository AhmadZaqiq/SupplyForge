# A1-12 Batch 5b — INV-011 Stock Reconciliation: Implementation Plan

**Plan mode.** Implementation-ready plan. No source changes made by this plan. To be executed by an implementation-capable agent.

## Goal

Implement a **read-only** stock reconciliation service per INV-011 (P1A): compare `StockBalance.OnHand` against `SUM(StockMovement.Qty)` per `(ProductId, WarehouseId, LocationId)`, report discrepancies, never modify inventory. No auto-correction.

This batch implements the reconciliation **service only**, not a scheduled job. Scheduling/worker is tracked as outstanding for A1 acceptance if INV-011/PLT-071 requires it. Do not claim INV-011 is fully complete merely because the service and tests pass.

## Scope (Batch 5b ONLY)

- Add `IStockReconciliationService` contract + report DTOs in `SupplyForge.Inventory.Contracts/Reconciliation/`
- Add `StockReconciliationService` implementation in `SupplyForge.Inventory.Infrastructure/`
- Register service in Host DI (`ServiceCollectionExtensions.cs`)
- Add integration tests against real SQL Server (throwaway DB pattern)
- Read-only queries only: `Database.SqlQueryRaw<T>`, no `SaveChanges`, no data mutation

## Out of scope (not this batch)

- No auto-correction of balances or movements
- No HTTP endpoint (reconciliation is a job/query; exposure is owner-deferred)
- No new migrations (read-only query against existing tables)
- No background worker/scheduling (scheduling tracked as outstanding for A1 acceptance)
- No Batch 5c (INV-013 history query) changes
- No changes to Batch 5a (ReplenishmentWorker) or other code
- No architecture changes, no new abstractions beyond the service + DTOs

## Key findings (evidence-based)

### 1. Reconciliation key and formula

**Key**: `(ProductId, WarehouseId, LocationId)` — identical to `StockBalance` composite primary key (`InventoryDbContext.cs:97`, `PK_StockBalance`).

**Formula**: `StockBalance.OnHand` = `SUM(StockMovement.Qty)` per key.

Evidence from `StockMovementPoster.PostInternalAsync` (`StockMovementPoster.cs:225-266`):
- New balance: `OnHand = movement.Qty` (line 243)
- Existing balance: `existing.OnHand = existing.OnHand + movement.Qty` (line 251)
- Same `SaveChangesAsync` persists both balance update and movement insert (line 265) — atomic within one ambient transaction
- Zero Qty rejected (lines 234-236, INV-NEG); unknown movement types rejected (`ValidateMovementTypeAndSign`, lines 131-142)

**Discrepancy categories** (classified by row existence, NOT by zero values):

| Category | BalanceExists | MovementExists | Value condition | Can occur via normal code? |
|----------|--------------|----------------|-----------------|---------------------------|
| `BalanceMismatch` | true | true | `OnHand != SUM(Qty)` | No — poster updates both atomically; only via direct SQL UPDATE on StockBalance |
| `OrphanedBalance` | true | false | any OnHand (including 0) | No — balance only created alongside movement insert (lines 238-247, 264-265); only via direct SQL INSERT on StockBalance |
| `OrphanedMovements` | false | true | any SUM(Qty) | No — poster always creates/updates balance in same SaveChanges as movement insert; only via direct SQL DELETE on StockMovement |

**Important**: A `StockBalance` row with `OnHand = 0` AND matching movements whose `SUM(Qty) = 0` is **legitimate** (stock fully issued out). It is NOT a discrepancy. Classification must use `BalanceExists`/`MovementExists` flags, not zero-value checks.

### 2. FULL OUTER JOIN query semantics

SQL Server supports `FULL OUTER JOIN`. The query selects keys via `COALESCE(b.ProductId, m.ProductId)` etc. so orphaned-movement rows (where `b` is NULL) still produce valid keys. Two bit flags expose row existence for classification:

```sql
SELECT
    COALESCE(b.ProductId, m.ProductId) AS ProductId,
    COALESCE(b.WarehouseId, m.WarehouseId) AS WarehouseId,
    COALESCE(b.LocationId, m.LocationId) AS LocationId,
    ISNULL(b.OnHand, 0m) AS ActualOnHand,
    ISNULL(m.MovementSum, 0m) AS ExpectedOnHand,
    ISNULL(b.OnHand, 0m) - ISNULL(m.MovementSum, 0m) AS Difference,
    CASE WHEN b.ProductId IS NOT NULL THEN 1 ELSE 0 END AS BalanceExists,
    CASE WHEN m.ProductId IS NOT NULL THEN 1 ELSE 0 END AS MovementExists
FROM inventory.StockBalance b
FULL OUTER JOIN (
    SELECT ProductId, WarehouseId, LocationId, SUM(Qty) AS MovementSum
    FROM inventory.StockMovement
    GROUP BY ProductId, WarehouseId, LocationId
) m ON b.ProductId = m.ProductId
   AND b.WarehouseId = m.WarehouseId
   AND b.LocationId = m.LocationId
WHERE ISNULL(b.OnHand, 0m) <> ISNULL(m.MovementSum, 0m)
   OR b.ProductId IS NULL
   OR m.ProductId IS NULL
```

**SQL projection type (internal, not in Contracts):**
`StockReconciliationService` defines a private record/struct matching every column returned by the raw SQL, including `BalanceExists` and `MovementExists` as `int` bit flags. This type is **not** exposed through `SupplyForge.Inventory.Contracts.Reconciliation`. It is only used internally to map into the public `StockReconciliationDiscrepancy` DTO.

**Classification logic in C#** (based on row-existence flags, not zero values):
- `BalanceExists == 1 && MovementExists == 1` → `BalanceMismatch`
- `BalanceExists == 1 && MovementExists == 0` → `OrphanedBalance`
- `BalanceExists == 0 && MovementExists == 1` → `OrphanedMovements`

**Implementation approach**: Use `DbContext.Database.SqlQueryRaw<StockReconciliationSqlRow>(sql)` where `StockReconciliationSqlRow` is the internal projection type — established pattern in production (`MasterDataSeed.cs:78`) and tests (37 matches across test projects). EF Core 10 supports it. Avoids keyless entity type or `FromSqlInterpolated` on DbSet (which requires entity-shaped results).

For `TotalStockKeysChecked`, a separate count query:

```sql
SELECT COUNT(*) AS Value FROM (
    SELECT ProductId, WarehouseId, LocationId FROM inventory.StockBalance
    UNION
    SELECT ProductId, WarehouseId, LocationId FROM inventory.StockMovement
) t
```

`UNION` deduplicates, so each distinct key is counted once regardless of appearing in one or both tables. The `AS Value` alias is required for compatibility with `Database.SqlQueryRaw<int>` (verified pattern in `NotificationDeliveryMigrationTests.cs:76-79` and `MasterDataSeed.cs:78-80`).

**Documented limitation**: The count query and discrepancy query are separate round trips. Under concurrent writes, they may observe different database states. No transaction/isolation complexity is introduced to solve this; the report is diagnostic.

### 3. Concurrent consistency

**No snapshot isolation configured.** Zero matches for `IsolationLevel`, `Snapshot`, `ReadCommitted`, or `TransactionScope` across the entire codebase. Default isolation is SQL Server READ COMMITTED.

StockBalance and StockMovement are updated in the same `SaveChangesAsync` call (`StockMovementPoster.cs:265`) within an `AmbientDbSession` transaction (`AmbientDbSession.cs:163-235`). When a posting transaction commits, both tables are updated atomically.

Under READ COMMITTED, a reconciliation query can observe a transient mismatch if it reads `StockBalance` before a posting transaction commits and `StockMovement` after (or vice versa). This is a **point-in-time diagnostic report**, not a consistency guarantee. Not every detected mismatch represents definitive corruption.

**Recommendation**: Do NOT add locking hints (`HOLDLOCK`, `TABLOCKX`, etc.) — that would introduce blocking on the write path and violate the "smallest safe solution" constraint. Document the READ COMMITTED behavior and transient-mismatch risk in the service XML doc.

### 4. Branch integrity

`StockBalance` has **no** `BranchId` column (`InventoryDbContext.cs:91-100`). Branch resolution is transitive: `WarehouseId` → `BranchId` via `IWarehouseBranchResolver.GetBranchIdAsync` (`MasterData.Contracts.Warehouse.IWarehouseBranchResolver:8-17`).

`StockMovement` carries `BranchId` directly (`A1_StockMovementAuditing` migration adds the column, line 13-19), resolved during posting in `StockMovementPoster.PostAsync` (lines 43-50).

**Decision**: Branch integrity (verifying `StockMovement.BranchId` matches the branch resolved from `WarehouseId`) is a SEPARATE invariant, NOT part of INV-011 reconciliation. INV-011 is strictly "StockBalance updated in the same DB transaction as movements; reconciliation job compares balances to movement sums" (PRD `docs/prd/05-03-inventory-INV.md:27`). Branch mismatch detection is out of scope and would require joining to MasterData.Warehouse, expanding the reconciliation beyond its mandate.

### 5. Report semantics

| Field | Meaning |
|-------|---------|
| `TotalStockKeysChecked` | Count of distinct `(ProductId, WarehouseId, LocationId)` keys across both `StockBalance` and `StockMovement` (UNION count). Includes keys that appear in only one table. May observe different state than discrepancy query under concurrent writes (separate round trip). |
| `ActualOnHand` | `StockBalance.OnHand` value for the key; `0` if no balance row exists. |
| `ExpectedOnHand` | `SUM(StockMovement.Qty)` for the key; `0` if no movement rows exist. |
| `Difference` | `ActualOnHand - ExpectedOnHand`. Positive = balance exceeds movement sum; negative = movement sum exceeds balance. |
| `DiscrepancyCount` | Number of rows in `Discrepancies` (keys where actual ≠ expected or one side is missing). |

### 6. Read-only guarantees

The service:
- Uses `Database.SqlQueryRaw<T>` (read-only projection, no entity tracking)
- Calls no `SaveChangesAsync`/`SaveChanges`
- Calls no `Add`/`Update`/`Remove` on any DbSet
- Enqueues no outbox messages
- Opens no ambient transaction (`IDbSessionFactory.BeginAsync`)
- Is pure SELECT against `inventory.StockBalance` and `inventory.StockMovement`

Cannot modify inventory or any operational data by construction.

### 7. OrphanedMovements test feasibility

Verified: StockMovement has INSTEAD OF triggers only on UPDATE and DELETE (`20261127171551_A1_StockMovementAuditing.cs:50-68`), and DENY UPDATE/DELETE (`line 72-74`). **INSERT is not blocked**. RowVersion is auto-generated (timestamp/rowversion). BranchId has a default value (all-zeros GUID). Nullable columns (SourceDocumentId, ReversalOfMovementId, CreatedByUserId, CorrelationId) default to NULL.

A direct SQL INSERT omitting RowVersion (auto-generated) and using the BranchId default is feasible:

```sql
INSERT INTO inventory.StockMovement (MovementId, MovementType, ProductId, WarehouseId, LocationId, Qty, UnitCost, SourceDocumentType, CreatedAt, BranchId)
VALUES (...)
```

No protections need to be disabled or bypassed. The test can insert an orphaned movement directly via raw SQL.

## Files affected

**New files:**
1. `src/Modules/Inventory/SupplyForge.Inventory.Contracts/Reconciliation/IStockReconciliationService.cs` — query contract
2. `src/Modules/Inventory/SupplyForge.Inventory.Contracts/Reconciliation/StockReconciliationReport.cs` — report record types
3. `src/Modules/Inventory/SupplyForge.Inventory.Infrastructure/StockReconciliationService.cs` — read-only implementation
4. `tests/Inventory.IntegrationTests/StockReconciliationTests.cs` — integration tests

**Modified file:**
5. `src/Host/SupplyForge.Host/ServiceCollectionExtensions.cs` — register `IStockReconciliationService` → `StockReconciliationService` (scoped), near other inventory registrations (~line 218)

## Design decisions

### Service interface

```csharp
public interface IStockReconciliationService
{
    Task<StockReconciliationReport> ReconcileAsync(CancellationToken cancellationToken = default);
}
```

### Report model

```csharp
public record StockReconciliationDiscrepancy(
    Guid ProductId,
    Guid WarehouseId,
    Guid LocationId,
    decimal ActualOnHand,
    decimal ExpectedOnHand,
    decimal Difference,
    string DiscrepancyType);

public record StockReconciliationReport(
    DateTimeOffset GeneratedAt,
    int TotalStockKeysChecked,
    int DiscrepancyCount,
    IReadOnlyList<StockReconciliationDiscrepancy> Discrepancies);
```

**Report size**: Full discrepancy report returned for this batch. No pagination, maximum-result cap, or streaming abstractions. Documented future consideration: for very large datasets, materializing the full discrepancy list in memory may be significant; a cap or pagination can be added later if needed.

### Implementation

`StockReconciliationService` takes `InventoryDbContext` in its constructor. `ReconcileAsync`:
1. Defines an internal `StockReconciliationSqlRow` record matching every column returned by the raw SQL (including `BalanceExists` and `MovementExists` as `int` bit flags). This type is private to the infrastructure project — not exposed through `SupplyForge.Inventory.Contracts.Reconciliation`.
2. Executes the FULL OUTER JOIN raw SQL via `Database.SqlQueryRaw<StockReconciliationSqlRow>(sql)` to get discrepancy rows.
3. Maps each `StockReconciliationSqlRow` to a public `StockReconciliationDiscrepancy`, classifying by row-existence flags:
   - `BalanceExists == 1 && MovementExists == 1` → `BalanceMismatch`
   - `BalanceExists == 1 && MovementExists == 0` → `OrphanedBalance`
   - `BalanceExists == 0 && MovementExists == 1` → `OrphanedMovements`
4. Executes the UNION count query via `Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM (...)"_)` to get `TotalStockKeysChecked`.
5. Returns `StockReconciliationReport` with `GeneratedAt = DateTimeOffset.UtcNow`.

### DI registration (Host)

Follow existing pattern (`ServiceCollectionExtensions.cs:215-218`):
```csharp
services.AddScoped<SupplyForge.Inventory.Contracts.Reconciliation.IStockReconciliationService,
    SupplyForge.Inventory.Infrastructure.StockReconciliationService>();
```

### Error handling

- Read-only: no transaction, no `SaveChanges`.
- Query failures propagate as exceptions.
- No partial results — full report or exception.

## Potential false positives / negatives

| Scenario | Result | Why |
|----------|--------|-----|
| Balance and movements both zero (stock fully issued) | No discrepancy | Both sides present, values match (0=0) |
| Movement reversed then re-posted | No discrepancy | Net SUM(Qty) matches balance |
| Direct SQL UPDATE on StockBalance.OnHand | Detected as BalanceMismatch | Poster is the only write path; values won't match |
| Direct SQL DELETE on StockMovement | Detected as OrphanedMovements | Balance exists, no movement rows for key |
| Direct SQL INSERT on StockBalance | Detected as OrphanedBalance | Balance row with no movements is anomalous |
| Balance OnHand=0, movements SUM=0 | No discrepancy | Legitimate: stock fully issued out |
| Concurrent movement during reconciliation | Possible transient mismatch | READ COMMITTED default; point-in-time diagnostic |

## Performance and indexes

- `IX_StockMovement_ProductId_WarehouseId_LocationId` (`A1InventoryLedger` migration, `20261125171326_A1InventoryLedger.cs:83-87`) supports the `GROUP BY` on `StockMovement`.
- `PK_StockBalance` clustered on `(ProductId, WarehouseId, LocationId)` (`InventoryDbContext.cs:97`) supports balance lookups.
- No covering index for `SUM(Qty)` aggregation — acceptable for P1A (run on demand, not hot path).
- No additional indexes needed (no schema changes).

## Integration tests

Using `ThrowawayDatabase` pattern from `ReplenishmentTests.cs` / `StockMovementPostingTests.cs` (real SQL Server, real migrations, throwaway DB per test). All tests use `SystemBranchScope.Create()` (system scope, matches `ReplenishmentTests.CreateSystemScope` at `ReplenishmentTests.cs:174-182`).

1. **INV_011_Reconciliation_NoDiscrepancies_WhenBalancesMatch** — post inbound + outbound movements via `StockMovementPoster` so `OnHand = SUM(Qty)`, reconcile, assert `DiscrepancyCount = 0`.
2. **INV_011_Reconciliation_ZeroBalanceWithMovements_IsNotDiscrepancy** — post movements that net to zero (e.g., Receipt 10 + Issue -10), assert balance OnHand=0 and zero discrepancies (validates zero-balance is legitimate).
3. **INV_011_Reconciliation_DetectsBalanceMismatch** — post movements, then directly UPDATE `StockBalance.OnHand` via raw SQL, reconcile, assert one `BalanceMismatch` with correct `ActualOnHand`/`ExpectedOnHand`.
4. **INV_011_Reconciliation_DetectsOrphanedBalance** — directly INSERT a `StockBalance` row with no movements, reconcile, assert one `OrphanedBalance` discrepancy.
5. **INV_011_Reconciliation_DetectsOrphanedMovements** — directly INSERT `StockMovement` rows with no corresponding balance (INSERT is not blocked by triggers; only UPDATE/DELETE are), reconcile, assert one `OrphanedMovements` discrepancy.
6. **INV_011_Reconciliation_MultipleStockKeys** — seed multiple `(ProductId, WarehouseId, LocationId)` keys with mixed scenarios, reconcile, assert correct per-key discrepancies and `TotalStockKeysChecked`.

Tests that simulate corruption use raw SQL `INSERT`/`UPDATE` directly against tables (not through `StockMovementPoster`), verifying detection without modifying operational data through normal code paths.

## Tests not added

- No HTTP endpoint tests (no endpoint exposed).
- No scheduling tests (no worker introduced).
- No branch-scoped user tests (system scope only; branch filtering is owner-deferred).
- No concurrency tests (transient mismatch under READ COMMITTED is documented, not tested).

## Architectural decisions requiring owner approval

1. **Whether to expose `IStockReconciliationService` via HTTP endpoint** — PRD INV-011 says "reconciliation job" (background/query), not an API. Endpoint exposure deferred.
2. **Whether reconciliation should support per-branch filtering for non-system scopes** — base implementation runs under `SystemBranchScope`; branch-filtered variant is a future decision.
3. **Whether to add a contract interface** (`IStockReconciliationService`) — follows `IAvailabilityQueryService` pattern (`SupplyForge.Inventory.Contracts.Availability.IAvailabilityQueryService`); owner to confirm.
4. **Scheduling/worker for INV-011** — Batch 5b implements the service only. If INV-011/PLT-071 requires a scheduled reconciliation job as part of A1 acceptance, scheduling is outstanding and requires separate owner approval (Batch 5c or later).

## Verification steps (run sequentially)

1. `dotnet build SupplyForge.slnx` — 0 errors, 0 warnings
2. `dotnet format SupplyForge.slnx --verify-no-changes` — exit 0
3. `dotnet test tests/Inventory.IntegrationTests/... --filter "FullyQualifiedName~StockReconciliationTests"` — new tests pass
4. `dotnet test tests/Inventory.IntegrationTests/... --filter "FullyQualifiedName~ReplenishmentTests"` — regression (existing tests pass)
5. `dotnet test tests/ArchitectureTests/...csproj` — 21/21 pass

## Risks

| Risk | Mitigation |
|------|------------|
| Concurrent movement during reconciliation causes transient mismatch | READ COMMITTED default (no snapshot isolation configured); report is diagnostic, documented in XML docs |
| FULL OUTER JOIN raw SQL must map to custom record type | `Database.SqlQueryRaw<T>` is established pattern (MasterDataSeed.cs:78, 37 test matches) |
| OrphanedBalance with OnHand=0 flagged as discrepancy | Intentional — a balance row without movements is anomalous regardless of value |
| Direct SQL corruption undetectable by triggers | Reconciliation detects BalanceMismatch/OrphanedBalance/OrphanedMovements but does not auto-correct |
| Full discrepancy report materialized in memory | Documented future consideration: for very large datasets, materializing the full list may be significant; a cap or pagination can be added later if needed |
| Count and discrepancy queries observe different state under concurrent writes | Documented; no transaction/isolation complexity introduced |

## Open questions (owner to answer before implementation)

1. Should `IStockReconciliationService` be registered as scoped (matching other inventory services) or singleton?
2. Should reconciliation include a `maxDiscrepancies` cap for large datasets?
3. Is returning discrepancies via the service result sufficient, or should they be logged/persisted (would require migration)?