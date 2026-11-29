# A1-5 — Stock Ledger & Balances: Implementation Plan

**Goal:** Implement the inventory ledger (`StockMovement`, `StockBalance`, `ProductCost`), atomic movement posting, WAC opening-blend math, reconciliation, movement history, opening-balance dry-run, and the real `ILocationDeactivationGuard` per PRD §5.3 (INV-001…004, INV-010…014, INV-080/081, INV-090/091, INV-100, WAC-01/02/08/09/11, INV-NEG, MOD-TXN-01…05, IDEM-01…07, DM-1…7, BRN-011…014), without touching E3/E4/Q-C docs or any completed A0/A1-1…4 work.

**Mode:** Plan only. No source edits, no migrations, no tests created yet. This plan is the deliverable.

---

## 1. Requirements Summary (A1-5)

| ID | Statement | Slice/Priority |
|----|-----------|----------------|
| INV-001 | Stock tracked per product, warehouse, location (lot/serial P2) | P1A |
| INV-002 | Quantity terms: On-hand, Reserved, Blocked, Picked-reserved, Available, In-transit, Incoming. Double-count rule. | P1A |
| INV-003 | Receiving/Quarantine/Returns/Staging: on-hand but not available for new reservations | P1A |
| INV-004 | Invariant: on_hand ≥ 0; available ≥ 0; unpicked_reserved ≤ eligible_on_hand; no double-reserve | P1A |
| INV-010 | Immutable StockMovement entries for every authorized stock movement | P1A |
| INV-011 | StockBalance updated in same DB transaction as movements; reconciliation job compares balances to movement sums; no ad-hoc balance edits | P1A |
| INV-012 | Reversals point to original; movements never edited/deleted | P1A |
| INV-013 | History by product, location, lot, source document, period, branch | P1A |
| INV-014 | Opening balances import with dry-run → OpeningBalance movements | P1A |
| INV-080 | Weighted-average cost; every issue records cost used | P1A |
| INV-081 | Stock value by warehouse, category, date | P1A |
| INV-090 | Returns location exists; customer-return workflow not enabled | P1A |
| INV-091 | Reject Returns-location inbound movements without authorized source document + reason | P1A |
| INV-100 | Availability query with all buckets + incoming date | P1A |
| WAC-01 | Costing scope = ProductId + WarehouseId | P1A |
| WAC-02 | OpeningBalance movements set initial qty and unit cost | P1A |
| WAC-08 | Zero-stock WAC = 0; no negative WAC | P1A |
| WAC-09 | WAC calculations retain higher-precision intermediates; store running average at scale 8 | P1A |
| WAC-11 | Inventory ADR defines cost-pool membership, transfer treatment, reversal eligibility, concurrency | P1A |
| INV-NEG | No negative stock anywhere in P1 | P1A |
| MOD-TXN-01/04 | Single DB transaction; no broker, no distributed transactions | P1A |
| IDEM-01…07 | Idempotency keys on movement-creating commands | P1A |
| DM-1…7 | BranchId, decimal scales, Guid keys, no cross-schema FKs, string status codes, history via immutable ledger, optimistic concurrency | P1A |
| BRN-011…014 | Branch isolation + 404/403 policy | P1A |

**Out of scope for A1-5 (later slices):** Reservations (INV-020…026 → A3), Transfers (INV-030…032 → A2/A4), Adjustments workflow posting (INV-040…042 → A1-7), WAC-03…07 receipt/issue/transfer costing (→ A1-6), Reorder/replenishment (INV-060/061 → A1-8), Approval engine (INV-041 → B1), WAC-07 late-reversal (→ B3/OD-03).

**A1-5 owns:** the ledger schema (StockMovement, StockBalance, ProductCost), the atomic write path that posts movements + updates balances, WAC opening-blend math only (WAC-02/WAC-08/WAC-09), the reconciliation job, movement history queries, opening-balance dry-run + import, and the real `ILocationDeactivationGuard` (replacing A1-4 placeholder per D2).

---

## 2. Current Architecture Relevant to A1-5

### Module layout (ADR-001, Option B)
`src/Modules/<Module>/` with `<Module>/` (domain), `<Module>.Contracts/` (leaf), `<Module>.Infrastructure/` (DbContext, migrations). Tests: `tests/<Module>.UnitTests`, `tests/<Module>.IntegrationTests`, `tests/ArchitectureTests`.

### Existing modules
- **Platform Core**: `platform` schema — Users, UserBranchScope, AuditLog, IdempotencyKey, DocumentSequence, JobRun, Notification. Owns `IIdempotencyStore` / `PlatformSharedServices` (MOD-1a shared table implementation).
- **Master Data**: `master_data` schema — Company, Branch, Product, Warehouse, StorageLocation. DbContext takes `ICurrentBranchScope` ctor; global query filters on Warehouse/StorageLocation.
- **Integrations**: `integrations` schema — OutboxMessage, InboxMessage, IntegrationLog.
- **Inventory**: does **not exist** yet (only `src/Modules/Inventory/.gitkeep`).

### Cross-module rules (MOD-1…10)
- Each module owns its tables; no module reads/writes another's tables.
- Cross-module reads via public query contracts; writes via public commands or outbox events in same TXN.
- Only Inventory posts stock movements (MOD-4).
- Inventory C/R depends on Master Data (reads Warehouse, Product, StorageLocation via contracts).
- Inventory E-subscribes to PurchaseOrderApproved/Cancelled/Revised (INV-063) — but INV-063 is A2, not A1-5.

### Ambient session (ADR-003)
`AmbientDbSessionFactory` joins N DbContexts on one shared SqlConnection + one SqlTransaction. Host owns the enlistment list. InventoryDbContext must be added so movement+balance writes join the same TXN as other module writes.

### Branch scope (A1-4 Part 2, Q-E option a)
`ICurrentBranchScope` scoped = `BranchScopeHolder.Scope`, default `NoBranchScope` (fail closed). InventoryDbContext follows same pattern: ctor-injected `ICurrentBranchScope`, global query filter on `WarehouseId` → branch via Warehouse.BranchId (transitive). Stock tables carry `WarehouseId` directly (A1-4 D1).

### Idempotency (existing, reusable)
Platform Core `IIdempotencyStore` / `PlatformSharedServices` implements `TryClaimAsync` / `CompleteAsync` / `FailAsync` on `platform.IdempotencyKey`. Claim inserts row with `Status="InProgress"` in its own `SaveChangesAsync`. Under the ambient session, that SaveChanges joins the shared TXN — claim rolls back with the TXN. PK on `Key` guarantees exactly-one-winner under concurrency (IDEM-05).

### Test patterns
- Unit tests: pure domain, no DB.
- Integration tests: `ThrowawayDatabase` — CREATE DATABASE → `IMigrator.MigrateAsync()` → assert → DROP DATABASE. Dev DB never touched.
- Migration tests: assert table counts, indexes, check constraints, FKs against `sys.tables`/`sys.indexes`/`sys.check_constraints`.
- Requirement ID in every test name (NFR-051).

---

## 3. Existing Code We Can Reuse

| File | Purpose for A1-5 |
|------|-----------------|
| `src/Modules/PlatformCore/.../Contracts/Security/ICurrentBranchScope.cs` | Scope abstraction; InventoryDbContext ctor-injects it |
| `src/Modules/PlatformCore/.../Security/BranchScopeHolder.cs` | Scoped holder; default `NoBranchScope` |
| `src/Modules/PlatformCore/.../Security/SystemBranchScope.cs` | Seed/migration/system scope |
| `src/Modules/PlatformCore/.../Security/RequestBranchScope.cs` | Request scope shape |
| `src/Modules/PlatformCore/.../Services/BranchScopeProvider.cs` + `IBranchScopeProvider.cs` | Resolves request scope from UserBranchScope rows |
| `src/Host/.../ServiceCollectionExtensions.cs:180-183` | DI registrations pattern (holder, scope, provider, resolver) |
| `src/Host/.../Data/AmbientDbSession.cs` + `AmbientDbSessionFactory.cs` | Ambient TXN pattern; InventoryDbContext added to enlistment list |
| `src/Modules/MasterData/.../Data/MasterDataDbContext.cs` | Pattern: ctor-injected scope, global query filters, SaveChanges write guard, RowVersion, datetimeoffset |
| `src/Modules/MasterData/.../Data/ThrowawayDatabase.cs` (test) | Throwaway DB pattern to copy for Inventory tests |
| `src/Modules/MasterData/.../Contracts/Location/ILocationDeactivationGuard.cs` | Port A1-4 ships; Inventory implements real guard in A1-5 |
| `src/Modules/MasterData/.../Domain/Warehouse.cs`, `Branch.cs`, `StorageLocation.cs` | Referenced via Master Data contracts (no table access) |
| `src/Modules/PlatformCore/.../Data/PlatformCoreDbContext.cs` | Pattern for shared-table DbContext (NOT owned by Inventory) |
| `src/Shared/SupplyForge.Shared/Idempotency/IIdempotencyStore.cs` | Idempotency claim mechanism for movement commands (IDEM-01…04) |
| `src/Modules/PlatformCore/.../Services/PlatformSharedServices.cs` | `IIdempotencyStore` implementation (TryClaim/Complete/Fail) |
| `src/Host/SupplyForge.Host/Program.cs` | Seed scope sets `SystemBranchScope.Create()`; no Inventory seed in A1-5 |

---

## 4. Gaps in the Current Architecture

1. **Inventory module does not exist** — must be created from scratch.
2. **No StockMovement / StockBalance / ProductCost entities** — core ledger tables missing.
3. **No atomic write path** that posts movements + updates balances in one TXN.
4. **No WAC cost tracking** — ProductCost table + blend math missing.
5. **No reconciliation job** — balances vs movement sums comparison missing.
6. **No `ILocationDeactivationGuard` real implementation** — A1-4 placeholder allows everything; Inventory must replace it (D2).
7. **InventoryDbContext not registered** in Host DI or ambient session enlistment list.
8. **No architecture tests reference Inventory** — PLT_043, MOD_001, MOD_10 need extension.

---

## 5. StockBalance Schema Review (Resolved)

Proposed final schema for A1-5:

| Column | Type | Why it belongs in A1-5 | Needed now or later | Authoritative / Derived / Future |
|--------|------|----------------------|---------------------|----------------------------------|
| `ProductId` | Guid | INV-001: stock tracked per product. FK-free reference to Master Data.Product (DM-4). | Now | Authoritative |
| `WarehouseId` | Guid | INV-001: stock tracked per warehouse. A1-4 D1: every stock table carries WarehouseId directly. | Now | Authoritative |
| `LocationId` | Guid | INV-001: stock tracked per location. Location-level balance needed for availability queries. | Now | Authoritative |
| `OnHand` | decimal(18,4) | INV-001/INV-NEG: physical units, never negative. The core balance value. | Now | Authoritative |
| `RowVersion` | byte[] | DM-7: optimistic concurrency. Required on all entity tables. | Now | Authoritative |
| `CreatedAt` | datetimeoffset | A1-4 D3: set from TimeProvider, no SQL default. | Now | Authoritative |
| `UpdatedAt` | datetimeoffset? | A1-4 D3: set from TimeProvider, no SQL default. | Now | Authoritative |

**Deliberately NOT in A1-5 StockBalance:**

| Column | Why excluded | Belongs to |
|--------|-------------|------------|
| `Reserved` | Unpicked reservations are an A3 concept (INV-020…026). StockBalance.OnHand is authoritative in A1-5; Reserved is always 0 until A3. | A3 |
| `Blocked` | Balance-level blocked quantity is A1-A3 (location hold). Location-level IsBlocked already exists on StorageLocation (A1-4). Balance-level blocked qty not needed until explicit-hold workflow. | A1-A3 later |
| `PickedReserved` | Picking/dispatch concept (INV-024/026 → A4). | A4 |
| `CostPoolId` | Unnecessary indirection. WAC cost pool is per (ProductId, WarehouseId), implicit via those columns. No separate FK needed. | N/A |

**StockMovement schema (A1-5):**

| Column | Type | Why |
|--------|------|-----|
| `MovementId` | Guid | PK (DM-3) |
| `MovementType` | string | DM-5 string status code: Receipt, Issue, TransferOut, TransferIn, AdjustmentIn, AdjustmentOut, OpeningBalance, Reversal |
| `ProductId` | Guid | INV-001; DM-4 reference to Master Data.Product |
| `WarehouseId` | Guid | INV-001; A1-4 D1 direct WarehouseId |
| `LocationId` | Guid | INV-001 location-level tracking |
| `Qty` | decimal(18,4) | Signed: positive increases OnHand, negative decreases. Sum of Qty per (Product,Warehouse,Location) = OnHand. Enables simple reconciliation SUM(Qty). |
| `UnitCost` | decimal(18,2) | WAC-02: opening sets unit cost. DM-2 money scale. |
| `SourceDocumentType` | string | INV-013: history by source document |
| `SourceDocumentId` | Guid? | INV-013: history by source document |
| `ReversalOfMovementId` | Guid? | INV-012: reversals point to original |
| `CreatedAt` | datetimeoffset | Audit trail (DM-6) |
| `RowVersion` | byte[] | DM-7 |

**ProductCost schema (A1-5):**

| Column | Type | Why |
|--------|------|-----|
| `ProductId` | Guid | WAC-01: costing scope = ProductId + WarehouseId |
| `WarehouseId` | Guid | WAC-01: costing scope = ProductId + WarehouseId |
| `AvgCost` | decimal(18,8) | WAC-09: scale 8 running average |
| `QtyOnHand` | decimal(18,4) | WAC-03: pre-receipt on-hand at warehouse (all physical locations). WAC-08: zero-stock reset. |
| `RowVersion` | byte[] | DM-7 |
| `CreatedAt` | datetimeoffset | Audit trail |
| `UpdatedAt` | datetimeoffset? | Audit trail |

**Justification for separate ProductCost table:** WAC-01 explicitly scopes costing to ProductId+WarehouseId (warehouse level, not location level). StockBalance is location-level. Combining them would conflate concerns. A separate table keeps WAC math isolated and matches PRD's "costing scope" language.

---

## 6. SQL Server Concurrency Strategy (Resolved)

**Chosen strategy: Pessimistic locking with `UPDLOCK, ROWLOCK, HOLDLOCK` + consistent lock ordering, RowVersion as secondary check.**

Rationale: DM-7 explicitly states "rowversion alone ≠ stock concurrency solution (INV-021/D-14)". INV-021 leaves the SQL Server strategy to an Inventory ADR (D-14) with "no mandated hints in PRD." Inventory writes are low-frequency and correctness (no negative stock) is a hard invariant, so pessimistic locking is justified.

### How concurrent movement posting is protected

Inside the ambient TXN (ADR-003), before computing a new balance:

```sql
SELECT ... FROM inventory.StockBalance
WITH (UPDLOCK, ROWLOCK, HOLDLOCK)
WHERE ProductId = @p AND WarehouseId = @w AND LocationId = @l
```

- `UPDLOCK` takes update locks on read, held until TXN end — prevents other readers from taking update locks on the same row.
- `ROWLOCK` limits lock granularity to the row (not page/table escalation).
- `HOLDLOCK` (serializable) holds range locks, preventing concurrent inserts of the same key.

The first poster locks the row; the second blocks until the first commits, then re-reads the committed value and proceeds. No lost updates.

### How concurrent creation of a previously nonexistent StockBalance row is handled

Two threads both try to INSERT a new row for (Product, Warehouse, Location) that doesn't exist yet:

1. Each issues `SELECT ... WITH (UPDLOCK, HOLDLOCK) WHERE ProductId=@p AND WarehouseId=@w AND LocationId=@l` — finds no row.
2. `HOLDLOCK` takes a key-range lock on the index range where the row would be inserted.
3. One thread proceeds to INSERT; the other blocks on the key-range lock.
4. After the first commits, the second's `SELECT` now finds the row (committed), takes UPDLOCK on it, and proceeds to UPDATE.
5. Backstop: PK unique constraint on `(ProductId, WarehouseId, LocationId)` prevents duplicates at the schema level. A lost-race INSERT that somehow slips through gets a PK violation → catch, re-read existing row, proceed.

### How deadlocks could occur

Deadlocks occur when two threads lock multiple StockBalance rows in different orders (e.g., thread A locks row X then Y; thread B locks Y then X).

**Mitigation: Consistent lock ordering.** All movement posting locks StockBalance rows ordered by `(ProductId, WarehouseId, LocationId)` before any write. If a movement affects multiple locations (e.g., transfer), all involved rows are locked in this order upfront.

ProductCost rows are locked in the same `(ProductId, WarehouseId)` order. StockBalance before ProductCost (fixed code path order) prevents cross-table deadlocks.

### Whether RowVersion alone is sufficient

**No.** DM-7 explicitly prohibits relying on RowVersion alone for stock concurrency. RowVersion catches stale writes at SaveChanges time but requires caller-level retry logic and still allows the "read-compute-write" race window. RowVersion is kept as a secondary check (belt and suspenders) but pessimistic locking is the primary concurrency control.

### Whether pessimistic locking is justified and where

**Justified:** No-negative-stock is a hard invariant (INV-NEG, INV-004). Inventory writes are low-frequency. Correctness outweighs throughput.

**Where:** On StockBalance rows affected by a movement (OnHand update), and on ProductCost rows when WAC is updated (Increment 3). Not on StockMovement (immutable INSERT-only). Not on reads (history queries use NOLOCK-free standard reads; global query filter handles branch scope).

### Integration tests to prove the strategy

- `INV_NEG_ConcurrentPosts_DoNotGoNegative`: Two concurrent threads each post movements that would drive OnHand below zero if both succeeded; exactly one succeeds, the other is rejected or retries.
- `INV_NEG_ConcurrentSameBalance_ExactlyOneWins`: Two concurrent posts to the same (Product, Warehouse, Location) StockBalance; both complete without lost update; final OnHand = initial − sum of both.
- `DM_7_RowVersion_StaleWriteFails`: Load, modify in another context, save → `DbUpdateConcurrencyException`.

---

## 7. Ledger Semantics (Resolved)

### Movement quantity and sign convention

**Qty is signed decimal(18,4).** Positive = increases OnHand. Negative = decreases OnHand.

- `Receipt`: Qty > 0 (increases OnHand at receipt location)
- `Issue`: Qty < 0 (decreases OnHand — dispatch, adjustment out, supplier return ship)
- `TransferOut`: Qty < 0 (decreases OnHand at source)
- `TransferIn`: Qty > 0 (increases OnHand at destination)
- `AdjustmentIn`: Qty > 0 (increases OnHand — count overage)
- `AdjustmentOut`: Qty < 0 (decreases OnHand — count shortage, damage)
- `OpeningBalance`: Qty > 0 (increases OnHand — initial load)
- `Reversal`: Qty < 0 (negates original movement; Qty = -original.Qty)

**Mathematical invariant:** `SUM(Qty) GROUP BY (ProductId, WarehouseId, LocationId) = StockBalance.OnHand`. This makes reconciliation (INV-011) a direct comparison.

### Movement types (DM-5 string codes)

`Receipt`, `Issue`, `TransferOut`, `TransferIn`, `AdjustmentIn`, `AdjustmentOut`, `OpeningBalance`, `Reversal`.

### Reversal semantics (INV-012)

- A Reversal movement points to the original via `ReversalOfMovementId`.
- Reversal Qty = -original.Qty, same Product/Warehouse/Location as original.
- Reversal posts at current WAC (costing treatment deferred to A1-6/WAC-07; A1-5 records the movement only).
- Original movement is never edited or deleted (INV-012, INV-010 immutability).

### Movement immutability (INV-010, INV-012)

- StockMovement rows are INSERT-only. No UPDATE, no DELETE through InventoryDbContext.
- SaveChanges write guard rejects any attempt to modify or remove a StockMovement entity.

### How StockBalance is derived and maintained

- **Maintained incrementally:** Each movement posting updates StockBalance.OnHand by adding Qty (signed) in the same TXN.
- **Derived for reconciliation:** `SUM(Qty)` from StockMovement per (Product, Warehouse, Location) is the source of truth; StockBalance.OnHand is the cache. Reconciliation compares them (INV-011).
- Initial state: no StockBalance row exists until the first movement for that (Product, Warehouse, Location). A movement creating a new row INSERTs StockBalance with OnHand = Qty.

### Location-level stock tracking

StockBalance is per `(ProductId, WarehouseId, LocationId)`. Location type (Storage/Receiving/Quarantine/Returns/Staging) is on `master_data.StorageLocation` (A1-4). Availability filtering (INV-002/003) is a query concern, not a balance-column concern in A1-5.

### Warehouse-level ProductCost/WAC relationship

ProductCost is per `(ProductId, WarehouseId)` — warehouse level, not location level (WAC-01). It references StockBalance implicitly via `(ProductId, WarehouseId)`; no FK to StockBalance (DM-4 no cross-schema FKs — plain Guid columns).

WAC-03: receipt uses pre-receipt on-hand at the warehouse (all physical locations), which is `SUM(StockBalance.OnHand)` for that Product+Warehouse across all locations.

### How movement posting remains atomic

Single `SaveChangesAsync` on InventoryDbContext within the ambient TXN (ADR-003). All writes (StockMovement INSERT + StockBalance INSERT/UPDATE + ProductCost INSERT/UPDATE) commit or roll back together. If Inventory is enlisted with other module DbContexts via `AmbientDbSessionFactory`, all join the same SqlTransaction.

---

## 8. Opening Balance and Reconciliation (Resolved)

### Dry-run (INV-014)

- **Strictly read-only:** Validates import data without writing anything to the DB.
- Validates: Product exists; Warehouse exists and is active; Location exists in that warehouse; Qty ≥ 0; no duplicate `(Product, Warehouse, Location)` in the import file; opening would not drive negative WAC denominator (WAC-02).
- Returns: validation result + preview of movements that would be created.
- Never creates StockMovement or StockBalance rows.

### Import (INV-014)

- **Atomic:** Same TXN as movement posting (Increment 2). Each opening row → `StockMovement(MovementType=OpeningBalance)` + `StockBalance` upsert + `ProductCost` upsert.
- **Idempotent:** Same import batch run twice → no duplicate movements. Uses idempotency key per import batch (IDEM-03: same key + same payload → replay, no new side effects).
- WAC-02: OpeningBalance sets initial Qty and unit cost. Multiple openings allowed only while reconciling import (dry-run first). Opening never drives negative WAC denominator (qty=0 + cost>0 → new WAC = receipt cost per WAC-08).

### Duplicate and conflicting rows

- **Duplicate rows** (same Product+Warehouse+Location twice in one import): detected in dry-run → error. Also backstopped by PK unique constraint on `StockBalance(ProductId, WarehouseId, LocationId)`.
- **Conflicting rows** (same key, different Qty in one import): detected in dry-run → error.

### Reconciliation (INV-011)

- **Source of truth:** StockMovement (immutable ledger).
- **Expected balance per (Product, Warehouse, Location):** `SUM(Qty)` from all StockMovement rows.
- **Comparison:** StockBalance.OnHand vs movement sum.
- **Drift reporting only:** Reconciler reports drift (product, warehouse, location, expected, actual, delta). It does NOT auto-correct balances — manual intervention required.
- **Read-only:** No writes to StockBalance or StockMovement.
- **No ad-hoc balance edits:** Architecture test asserts StockBalance is written only through the Inventory write path.

---

## 9. Idempotency Review (Resolved)

### Existing Platform Core implementation

`src/Shared/SupplyForge.Shared/Idempotency/IIdempotencyStore.cs`:
- `TryClaimAsync(key, payloadHash)` — inserts `IdempotencyKey` row with `Status="InProgress"` via `SaveChangesAsync`. PK on `Key` ensures exactly-one-winner under concurrency (IDEM-05). Loser re-reads and returns winner's status.
- Returns: `Claimed` / `AlreadyCompleted` / `InProgress` / `PayloadMismatch`.
- `CompleteAsync(key, responseSnapshot)` — marks `Completed`.
- `FailAsync(key)` — marks `Failed`.

`PlatformSharedServices` (Platform Core Infrastructure) implements this against `platform.IdempotencyKey`.

### Reuse decision: YES — reuse `IIdempotencyStore` directly

No new idempotency system needed. Inventory movement commands call `TryClaimAsync` before posting. Under the ambient session, `PlatformCoreDbContext` shares the same SqlTransaction as `InventoryDbContext`, so the claim is part of the ambient TXN and rolls back with it.

### How it handles each scenario

| Scenario | Behavior |
|----------|----------|
| Concurrent requests, same key | PK on `IdempotencyKey.Key`: exactly one insert wins (`Claimed`). Loser re-reads, returns `InProgress`/`AlreadyCompleted`/`PayloadMismatch`. IDEM-05 satisfied. |
| Failed/rolled-back request | Claim was part of ambient TXN → rolled back → key doesn't exist. Retry creates new claim. No stale `InProgress` blocking. |
| Repeated successful request | Key = `Completed`. Retry returns `AlreadyCompleted` → replay original result, no new movement. IDEM-03 satisfied. |
| Same key, different payload | `PayloadMismatch` → 409/422, do not execute. IDEM-04 satisfied. |
| Duplicate movement prevention | Same key + same payload → `AlreadyCompleted` → no new StockMovement. IDEM-03 satisfied. |
| Source-document uniqueness | Include `SourceDocumentType` + `SourceDocumentId` in the payload hash. Same source document posted twice with same key = duplicate. |

### Key scope convention

`movement:{SourceDocumentType}:{SourceDocumentId}` — unique per operation type + source document (IDEM-02: "per operation type + user/client + logical resource").

---

## 10. Scope and Dependency Review (Resolved)

### A1-5 does NOT implement (future slices)

- Sales reservations (INV-020…026 → A3)
- Purchase receiving / GR posting (→ A2)
- Transfers (INV-030…032 → A2/A4)
- Adjustments workflow posting (INV-040…042 → A1-7)
- Approval engine (INV-041 → B1)
- WAC-03…07 receipt/issue/transfer costing (→ A1-6)
- Reorder/replenishment (INV-060/061 → A1-8)
- WAC-07 late-reversal eligibility (→ B3/OD-03)
- Customer returns workflow (INV-090 says location exists but workflow not enabled; INV-091 rejects inbound movements without authorized doc — this IS A1-5)

### A1-5 DOES implement

- StockMovement schema + immutability + reversal linkage
- StockBalance schema + on-hand tracking (Product+Warehouse+Location)
- ProductCost schema + WAC opening-blend math (WAC-02, WAC-08, WAC-09)
- Atomic movement posting + balance update (single SaveChanges, ambient TXN)
- Negative stock prevention (INV-NEG, INV-004)
- Reconciliation job (INV-011, drift detection only)
- Movement history queries (INV-013)
- Opening-balance dry-run + import (INV-014, WAC-02)
- `ILocationDeactivationGuard` real implementation (MD-042, D2)
- Idempotency via Platform Core `IIdempotencyStore` (IDEM-01…04)
- Branch scope on inventory tables (BRN-011…014, Q-E)
- Architecture tests extended for Inventory module graph

### Dependency direction (MOD-1/MOD-5 acyclic)

`Platform Core → Master Data → Inventory`. Inventory references `MasterData.Contracts` (leaf) only. No `Inventory → MasterData.Infrastructure`. No cross-module table access.

---

## 11. Risks and Mitigations

| Risk | Mitigation |
|------|------------|
| Negative stock under concurrent posting (INV-NEG) | Pessimistic lock `UPDLOCK, ROWLOCK, HOLDLOCK` on StockBalance rows in (ProductId, WarehouseId, LocationId) order; reject if OnHand < 0 |
| Balance/ledger drift (INV-011) | Same TXN for movements + balances; reconciliation compares; arch test asserts StockBalance written only through Inventory path |
| Concurrency on new StockBalance row | `HOLDLOCK` key-range lock on existence check + PK unique constraint backstop |
| Deadlocks | Consistent lock ordering `(ProductId, WarehouseId, LocationId)` for StockBalance; `(ProductId, WarehouseId)` for ProductCost; StockBalance before ProductCost |
| Cross-module table access (MOD-1) | Inventory references only MasterData.Contracts; no Inventory → MasterData.Infrastructure reference |
| Dev DB accidentally modified | ThrowawayDatabase pattern for all integration tests; migration files only |
| WAC assumptions unapproved (TD-5, OD-03) | A1-5 implements only opening-blend (WAC-02) and zero-stock (WAC-08); WAC-03…07 deferred to A1-6 |
| Approval engine missing (INV-041 → B1) | A1-5 posts movements without approval gating; approval is A1-7/B1 |
| Test parallelism contention (HANDOFF §12) | GUID-named throwaway DBs; run Inventory project sequentially if needed |

---

## 12. Incremental Implementation Plan

### Increment 1 — Inventory module scaffolding + StockMovement/StockBalance/ProductCost schema (schema only)

**Goal:** Create Inventory module with ledger schema; migration file only; tests pass; no dev DB changes; no write path.

**Files created:**
1. `src/Modules/Inventory/SupplyForge.Inventory/SupplyForge.Inventory.csproj`
2. `src/Modules/Inventory/SupplyForge.Inventory/ModuleMarker.cs`
3. `src/Modules/Inventory/SupplyForge.Inventory.Domain/StockMovement.cs` — MovementId, MovementType, ProductId, WarehouseId, LocationId, Qty (signed), UnitCost, SourceDocumentType, SourceDocumentId, ReversalOfMovementId, CreatedAt, RowVersion
4. `src/Modules/Inventory/SupplyForge.Inventory.Domain/StockBalance.cs` — ProductId, WarehouseId, LocationId, OnHand, RowVersion, CreatedAt, UpdatedAt
5. `src/Modules/Inventory/SupplyForge.Inventory.Domain/ProductCost.cs` — ProductId, WarehouseId, AvgCost (scale 8), QtyOnHand, RowVersion, CreatedAt, UpdatedAt
6. `src/Modules/Inventory/SupplyForge.Inventory.Contracts/SupplyForge.Inventory.Contracts.csproj`
7. `src/Modules/Inventory/SupplyForge.Inventory.Contracts/ModuleContractsMarker.cs`
8. `src/Modules/Inventory/SupplyForge.Inventory.Infrastructure/SupplyForge.Inventory.Infrastructure.csproj`
9. `src/Modules/Inventory/SupplyForge.Inventory.Infrastructure/Data/InventoryDbContext.cs` — ctor `(options, ICurrentBranchScope)`, DbSets, schema `inventory`, global query filter on WarehouseId→branch, SaveChanges write guard (reject StockMovement update/delete; reject out-of-scope writes)
10. `src/Modules/Inventory/SupplyForge.Inventory.Infrastructure/Data/InventoryDbContextFactory.cs`
11. `src/Modules/Inventory/SupplyForge.Inventory.Infrastructure/Data/Migrations/2026XXXXXX_A1InventoryLedger.cs` (+ `.Designer.cs`, snapshot update) — creates `inventory.StockMovement`, `inventory.StockBalance`, `inventory.ProductCost`; PK on `(ProductId, WarehouseId, LocationId)` for StockBalance; PK on `MovementId` for StockMovement; PK on `(ProductId, WarehouseId)` for ProductCost; indexes `(ProductId, WarehouseId, LocationId)`, `(MovementType, CreatedAt)`; check constraint `OnHand >= 0`; no cross-schema FKs (plain Guid refs to Master Data)
12. `tests/Inventory.UnitTests/SupplyForge.Inventory.UnitTests.csproj`
13. `tests/Inventory.UnitTests/StockMovementTests.cs` — movement type values, signed Qty, immutability rules
14. `tests/Inventory.UnitTests/StockBalanceTests.cs` — default values, non-negative OnHand
15. `tests/Inventory.UnitTests/ProductCostTests.cs` — scale 8, zero-stock WAC reset
16. `tests/Inventory.IntegrationTests/SupplyForge.Inventory.IntegrationTests.csproj`
17. `tests/Inventory.IntegrationTests/ThrowawayDatabase.cs` — copy MasterData pattern, add InventoryDbContext options
18. `tests/Inventory.IntegrationTests/MigrationTests.cs` — Up creates 3 tables + indexes + checks; Down drops exactly those; DM-1/DM-2/DM-3/DM-5/DM-7 schema assertions

**Files modified:**
- `SupplyForge.slnx` — add 5 new projects
- `tests/ArchitectureTests/SupplyForge.ArchitectureTests.csproj` — add Inventory project references
- `tests/ArchitectureTests/*.cs` — extend PLT_043 (Inventory.Contracts is leaf), MOD_001 (Inventory → MasterData.Contracts-only)

**Database:** Migration file `2026XXXXXX_A1InventoryLedger` creating `inventory.StockMovement`, `inventory.StockBalance`, `inventory.ProductCost`. Never applied to dev DB.

**Deliberately NOT in Increment 1:**
- PostMovement / write path (Increment 2)
- WAC cost calculations (Increment 3)
- `ILocationDeactivationGuard` real implementation (Increment 4)
- Reconciliation (Increment 5)
- History queries / opening import (Increment 6)
- Host DI registration (Increment 7)

**Business rules (schema only):** DM-1 BranchId transitive via WarehouseId; DM-2 scales (qty 18,4, money 18,2); DM-3 Guid keys; DM-4 no cross-schema FKs; DM-5 string movement types; DM-7 RowVersion; INV-NEG `OnHand >= 0` check constraint.

**Transaction:** None yet (schema only).

**Concurrency:** RowVersion on all three tables (secondary check; primary pessimistic locking comes in Increment 2).

**Acceptance:** `dotnet build` 0/0; `dotnet test` on new projects passes; `dotnet format --verify-no-changes` clean; migration test passes on throwaway DB.

---

### Increment 2 — Atomic movement posting + balance update (core TXN)

**Files created/modified:**
- `src/Modules/Inventory/SupplyForge.Inventory.Infrastructure/StockMovementPoster.cs` — coordinates: pessimistic-lock StockBalance rows, validate non-negative, apply signed Qty, update StockBalance, insert StockMovement
- `src/Host/SupplyForge.Host/ServiceCollectionExtensions.cs` — register InventoryDbContext; add to AmbientDbSessionFactory enlistment list

**Business rules:** INV-010 (immutable movements), INV-011 (same TXN), INV-NEG (reject if OnHand < 0), INV-004 (available ≥ 0 — trivially true since Reserved=0 in A1-5), INV-012 (no StockMovement update/delete), WAC-02 (opening blend via ProductCost in Increment 3; StockMovementPoster calls WAC service)

**Transaction:** Single SaveChanges within ambient TXN.

**Concurrency:** `UPDLOCK, ROWLOCK, HOLDLOCK` on affected StockBalance rows in `(ProductId, WarehouseId, LocationId)` order.

**Acceptance:** New integration tests pass (atomic posting, negative stock rejected, same-TXN rollback); arch tests still pass.

---

### Increment 3 — WAC cost tracking (opening blend only)

**Files created/modified:**
- `src/Modules/Inventory/SupplyForge.Inventory.Infrastructure/WacCostPool.cs` — opening blend (WAC-02), zero-stock reset (WAC-08), scale 8 (WAC-09)
- `tests/Inventory.UnitTests/WacCostPoolTests.cs`

**Business rules:** WAC-01 (ProductId+WarehouseId bucket), WAC-02 (opening sets initial), WAC-08 (zero → WAC=0), WAC-09 (scale 8), no negative WAC.

---

### Increment 4 — `ILocationDeactivationGuard` real implementation (MD-042)

**Files created/modified:**
- `src/Modules/Inventory/SupplyForge.Inventory.Infrastructure/Location/StockBalanceLocationDeactivationGuard.cs` — checks StockBalance.OnHand > 0
- `src/Host/SupplyForge.Host/ServiceCollectionExtensions.cs` — replace placeholder registration

---

### Increment 5 — Reconciliation job (INV-011)

**Files created/modified:**
- `src/Modules/Inventory/SupplyForge.Inventory.Infrastructure/Reconciliation/StockBalanceReconciler.cs` — compares StockBalance.OnHand to SUM(Qty); reports drift only
- `tests/Inventory.IntegrationTests/ReconciliationTests.cs`

---

### Increment 6 — Movement history queries + opening-balance dry-run (INV-013, INV-014)

**Files created/modified:**
- `src/Modules/Inventory/SupplyForge.Inventory.Contracts/` — `IStockMovementQuery`, `IOpeningBalanceImport`
- `src/Modules/Inventory/SupplyForge.Inventory.Infrastructure/` — implementations
- `tests/Inventory.IntegrationTests/MovementHistoryTests.cs`, `OpeningBalanceDryRunTests.cs`

---

### Increment 7 — Architecture tests + Host wiring + format

**Files modified:**
- `tests/ArchitectureTests/*.cs` — extend PLT_043, MOD_001, MOD_10 for Inventory
- `src/Host/SupplyForge.Host/ServiceCollectionExtensions.cs` — register InventoryDbContext (if not done in Increment 2), add to ambient session

---

## 13. Testing Strategy

| Layer | Pattern | DB | Examples |
|-------|---------|-----|----------|
| Unit | Pure domain, xUnit, no DB | None | WAC math, non-negative validation, movement type values, signed Qty |
| Integration | ThrowawayDatabase (CREATE/DROP) | Real SQL Server, throwaway DB | Migration boundary, atomic posting, negative stock rejection, reconciliation drift, opening dry-run, concurrent posting |
| Architecture | Reflection over assemblies | None | MOD-1, PLT-043, MOD-10 for Inventory |

All test names carry requirement IDs (NFR-051): `INV_010_...`, `INV_011_...`, `INV_NEG_...`, `WAC_02_...`, `WAC_08_...`, `BRN_012_...`, `MIGRATION_A1InventoryLedger_...`, `DM_7_...`, etc.

**No test weakened, skipped, or deleted** (project rule 4).

**Test parallelism:** Inventory integration tests use GUID-named throwaway DBs; run sequentially if contention appears.

---

## 14. Unresolved Decisions Requiring Owner Approval

| # | Decision | Status | Why |
|---|----------|--------|-----|
| None | All design decisions resolved by analysis (schema, concurrency, ledger semantics, opening balance, idempotency, scope) | — | No PRD-marked `NEEDS OWNER APPROVAL` items block A1-5. WAC-07 (OD-03) and INV-065 (OD-07) are already deferred to later slices. Owner can correct any proposed design decision. |

If the owner disagrees with any resolved design decision, that becomes a new unresolved item to address before implementation.

---

## 15. Recommendation: Is A1-5 Ready to Begin?

**Yes.** All design decisions are resolved by analysis against the PRD and existing code. No owner decisions are blocking.

**Preconditions:**
1. No migration applied to dev DB — migration files only (project constraint).
2. A1-4 Part 2 remains uncommitted — A1-5 must not overwrite or mix with the uncommitted E1/E2 fixes in the working tree.
3. Increment 1 is schema-only — no write path, no WAC math, no reconciliation.

**Plan file:** `.kilo/plans/1795613726-a1-5-inventory-ledger.md`
