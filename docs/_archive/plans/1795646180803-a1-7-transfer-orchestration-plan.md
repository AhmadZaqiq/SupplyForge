# A1-7 Transfer Orchestration — Implementation Plan

**Increment:** A1-7 Transfer Orchestration
**Source of truth:** PRD `05-03-inventory-INV.md` §5.3 (INV-030…032, INV-040, INV-042, INV-014), `02b-users-roles-branches.md` (BRN-020–023), `04a-module-map-and-rules.md` (MOD-1…10), `04c-idempotency-transactions-outbox.md` (MOD-TXN-01…05, IDEM-01…07), `06a-global-invariants-location-negative-stock.md` (INV-NEG, §6.2)
**Excluded:** INV-041 (threshold approval → B1/ADR-007), HTTP endpoints (no permission matrix), WAC-07 (reversal eligibility → OD-03), inter-branch approval routing (BRN-021 → blocked on B1)

---

## 1. Requirements Traceability

| Req ID | Statement | A1-7 Scope | Status |
|--------|-----------|------------|--------|
| INV-030 | Same-warehouse location move immediate. Inter-warehouse: Draft, Approved, In Transit, Received (partial allowed), Closed, Cancelled. | Transfer lifecycle + posting | To implement |
| INV-031 | In-transit visible; not available in either warehouse. | In Transit status semantics | To implement |
| INV-032 | Ship vs receive difference → approved adjustment. | Adjustment doc for shortfall (audit only, no extra movement) | To implement |
| INV-040 | Reason code, comment, lines. Statuses: Draft, Pending Approval, Approved, Posted, Rejected. | Adjustment document + posting | To implement |
| INV-041 | Threshold approval. | **BLOCKED** on B1 | Not in A1-7 |
| INV-042 | Posting creates movements; never below zero. | Poster negative-stock guard | Leverage existing |
| INV-014 | Opening balances import with dry-run → OpeningBalance movements. | Opening import + dry-run → post | To implement |
| WAC-05 | TransferOut at source WAC; TransferIn blends at source cost. | Poster delegates WAC | Leverage A1-6 |
| WAC-01 | Costing scope = ProductId + WarehouseId. | TransferOut source, TransferIn dest | Leverage A1-6 |
| BRN-020 | Inter-warehouse = same or different branch. | Transfer doc carries BranchId | To implement |
| BRN-021 | Inter-branch requires approval routing. | **FAIL CLOSED** until B1 | To implement (fail closed) |
| BRN-022 | In-transit not available in either branch. | In Transit status | To implement |
| BRN-023 | Destination receive + putaway per §5.5. | TransferIn at destination | To implement |
| INV-NEG | No negative stock anywhere. | Poster guard | Leverage existing |
| IDEM-01…07 | Idempotency key; same key+payload → replay. | Per-operation keys | To implement |
| MOD-TXN-01 | Sync orchestration, one DB TXN per operation. | Ambient session | To implement |
| MOD-1 | Inventory owns its tables; cross-module reads via contracts. | New Inventory tables only | To implement |
| MOD-4 | Only Inventory posts stock movements. | Via StockMovementPoster | Leverage existing |

---

## 2. Design Decisions

### D-1: Domain entities in Inventory.Domain
`Transfer`, `Adjustment`, `AdjustmentLine`, `OpeningImport`, `OpeningImportLine` — pure POCOs, no framework references.

### D-2: Orchestrators in Inventory.Infrastructure
`TransferOrchestrator`, `AdjustmentOrchestrator`, `OpeningImportOrchestrator` — coordinate document persistence + movement posting via `StockMovementPoster` within an ambient session.

### D-3: No HTTP endpoints
No permission matrix (PLT-022). Domain + infrastructure + tests only.

### D-4: Transfer transaction boundaries
- **Same-warehouse**: TransferOut + TransferIn posted atomically in ONE ambient transaction. Draft → Approved → Closed.
- **Inter-warehouse shipping**: TransferOut posted + Transfer set to InTransit in ONE ambient transaction.
- **Inter-warehouse receiving**: Each partial receipt posts TransferIn + updates Transfer.ReceivedQty in ONE ambient transaction per receipt.
- **Cancellation**: Draft or Approved only. No movements posted.

### D-5: Partial receiving data model
`Transfer` table columns:
- `Qty` (decimal 18,4) — total transfer qty (> 0)
- `ShippedQty` (decimal 18,4) — qty shipped at source (set on TransferOut post)
- `ReceivedQty` (decimal 18,4) — cumulative qty received at dest
- `Status` — Draft/Approved/InTransit/Received/Closed/Cancelled
- `RemainingQty` = `ShippedQty − ReceivedQty` (computed, not stored)

Each partial receipt:
1. Begin ambient session (IDbSessionFactory.BeginAsync)
2. Lock Transfer row via `WITH (UPDLOCK, ROWLOCK, HOLDLOCK)` on `TransferId` — serializes concurrent receives for the same Transfer, prevents lost updates to ReceivedQty
3. Re-read `ShippedQty` and `ReceivedQty` inside the lock
4. Validate `requestedQty <= ShippedQty − ReceivedQty` (no over-receipt)
5. Check `StockMovements.Any(m => m.SourceDocumentId == receiveId)` → if true, this is a replay; skip posting, skip ReceivedQty update
6. Generate unique `receiveId` (Guid) → `SourceDocumentId` = receiveId, idempotency key = `transfer:{TransferId}:receive:{receiveId}`
7. Call `poster.PostAsync(receiveMovement, idemKey, hash, ct)` — posts TransferIn to ambient TXN
   - If `AlreadyCompleted` (retry after commit): PostAsync returns early, movement already exists → skip step 8
   - If new: movement posted to ambient TXN
8. If movement was newly posted (not a replay): increment `Transfer.ReceivedQty`, update `Status` to `Received`/`Closed`
9. Commit ambient session
10. Complete idempotency key (inside PostAsync)

### D-6: INV-032 accounting (audit-only adjustment, no double-counting)
**TransferOut already deducts the full `ShippedQty` at source.** TransferIn adds `ReceivedQty` at dest. The shortfall (`ShippedQty − ReceivedQty`) is already captured by the TransferOut/TransferIn imbalance — no additional StockMovement is needed.

Two kinds of Adjustment documents:
1. **Normal INV-040 adjustment** (no `SourceDocumentType`): posts AdjustmentIn/AdjustmentOut movements via `StockMovementPoster`. Stock changes.
2. **Transfer-shortfall reconciliation** (`SourceDocumentType = "Transfer"`, `SourceDocumentId = TransferId`): audit/documentation only. Created with `Status = Posted`, lines document the shortfall qty, but creates **no StockMovements**. Stock is already correct via TransferOut/TransferIn imbalance.

Example:
- Source: TransferOut −10 (all 10 left source) — final
- Dest: TransferIn +7 (7 arrived) — final
- Net system: −3 (3 units lost in transit — correctly captured by imbalance)
- Adjustment: posted, lines document 3-unit shortfall, no movement created

**Prevent duplicate reconciliation**: Before creating a transfer-shortfall Adjustment, check no existing Adjustment has `SourceDocumentType = "Transfer"` AND `SourceDocumentId = TransferId`. Only one adjustment per transfer.

**Cannot close with un-reconciled shortfall**: Close operation checks if an Adjustment exists for the transfer shortfall; if not, reject.

### D-7: Transfer cost preservation (verified against actual code)
`StockMovementPoster.PostAsync(StockMovement movement, ...)` returns `Task` but **mutates the passed-in movement object** — `movement.UnitCost = costUsed` is set inside `ApplyWacLogic` for TransferOut (`StockMovementPoster.cs:218-219`). After `PostAsync` returns, `transferOutMovement.UnitCost` contains the source WAC. The orchestrator reads this value and passes it as `TransferIn.UnitCost`. Every partial receipt uses the same source WAC from the original TransferOut movement.

### D-8: Idempotency correctness
`StockMovementPoster.PostAsync` returns `Task` (void) and does NOT expose whether a movement was posted or replayed. The orchestrator must determine this itself.

Flow per receive:
1. Begin ambient session
2. Lock Transfer row (HOLDLOCK)
3. Re-read `ReceivedQty`, validate `requestedQty <= ShippedQty − ReceivedQty`
4. Generate unique `receiveId` (Guid) → `SourceDocumentId` = receiveId
5. **Pre-check**: `StockMovements.Any(m => m.SourceDocumentId == receiveId)` → if true, this is a replay; skip `PostAsync`, skip `ReceivedQty` update
6. Idempotency key = `transfer:{TransferId}:receive:{receiveId}` — stable across retries of the same operation
7. Call `poster.PostAsync(receiveMovement, idemKey, hash, ct)` — posts TransferIn to ambient TXN
   - `AlreadyCompleted` cannot happen here because step 5 already caught replays; if it does, treat as replay (skip ReceivedQty update)
   - New movement posted to ambient TXN
8. Increment `Transfer.ReceivedQty`, update `Status` to `Received`/`Closed`
9. Commit ambient session
10. Idempotency key completed inside `PostAsync`

Why this works:
- **First-time receive**: movement doesn't exist (step 5) → PostAsync posts it → increment ReceivedQty ✓
- **Replay with same key**: movement exists (step 5) → skip PostAsync → don't increment ✓
- **Concurrent same-key calls**: `TryClaimAsync` returns `InProgress` for the second caller → throws `InvalidOperationException` (IDEM-05) ✓
- **Concurrent different-key calls**: different `receiveId`s → different movements → both increment ReceivedQty under HOLDLOCK serialization ✓
- **PostAsync throws after SaveChangesAsync but before CompleteAsync**: ambient TXN not committed yet → movement and idempotency claim rolled back on session dispose → retry with same key works fresh ✓

### D-9: Inter-branch authorization (fail closed)
- **Same-branch inter-warehouse**: Supported. Both warehouses in caller's branch scope.
- **Inter-branch (different branches)**: REJECTED in A1-7. BRN-021 approval routing (both branches or company-wide approver) is blocked on ADR-007/B1. Company-wide scope does **not** confer approval authority — inter-branch transfers are rejected regardless of caller scope until B1 implements ADR-007.
- Fail closed unless an explicitly documented authorization rule permits.

### D-10: WAC integration through existing StockMovementPoster
All movement posting delegates to `StockMovementPoster.PostAsync`. No WAC logic duplicated in orchestrators.

### D-11: Guid surrogate keys (PA-18)
All new entities use `Guid` PKs.

### D-12: No new module references
Inventory Domain references nothing. Inventory Infrastructure references only `MasterData.Contracts.Warehouse.IWarehouseBranchResolver`.

### D-13: Cross-module references are plain Guids (DM-4 / D4)
Transfer/Adjustment reference `master_data.Warehouse`, `master_data.StorageLocation`, `master_data.Product` via plain Guid columns. No EF FK constraints across module schemas. Application-level validation.

---

## 3. Transfer Lifecycle and State Transitions

### Same-warehouse (immediate)
```
Draft → Approved → Closed
          │         │
          └─[post TransferOut + TransferIn atomically]─┘
   Status: Closed when both legs posted
```

### Inter-warehouse (full lifecycle)
```
Draft → Approved → In Transit → Received (partial) → Closed
              │         │           │
              │         │           └─[post TransferIn, increment ReceivedQty]─┘
              │         └─[post TransferOut, set ShippedQty]───────────────────┘
              └─[approve, no movement]─────────────────────────────────────────┘

Cancelled: Draft or Approved only (no movements posted).
Closed requires: ReceivedQty == ShippedQty, OR shortfall adjustment exists.
```

- **Draft**: Created, no movements. Editable.
- **Approved**: Approved, ready to ship. No movements.
- **In Transit**: TransferOut posted. Stock deducted at source. Not available anywhere.
- **Received**: One or more TransferIn posted. Partial allowed.
- **Closed**: Fully received or shortfall reconciled via Adjustment.
- **Cancelled**: Draft or Approved only.

### Adjustment lifecycle
```
Draft → PendingApproval → Approved → Posted → Rejected
              │                                    ▲
              └─[reject at any pre-posted state]───┘
```
INV-041 (auto-PendingApproval, creator cannot approve) blocked on B1. No auto-routing.

### Opening import lifecycle
```
Draft → Validated (dry-run) → Posted → Rejected
   Dry-run: validates, no movements posted
   Posted: OpeningBalance movements via poster
```

---

## 4. Database Changes

### New tables (inventory schema)

**inventory.Transfer**
| Column | Type | Notes |
|--------|------|-------|
| TransferId | uniqueidentifier | PK |
| SourceWarehouseId | uniqueidentifier | Plain Guid (DM-4) |
| SourceLocationId | uniqueidentifier | Plain Guid (DM-4) |
| DestWarehouseId | uniqueidentifier | Plain Guid (DM-4) |
| DestLocationId | uniqueidentifier | Plain Guid (DM-4) |
| ProductId | uniqueidentifier | Plain Guid (DM-4) |
| Qty | decimal(18,4) | > 0 |
| ShippedQty | decimal(18,4) | Set on TransferOut post |
| ReceivedQty | decimal(18,4) | Cumulative received at dest |
| Status | nvarchar(30) | Draft/Approved/InTransit/Received/Closed/Cancelled |
| BranchId | uniqueidentifier | Branch isolation |
| CreatedAt | datetimeoffset | |
| UpdatedAt | datetimeoffset | nullable |
| RowVersion | rowversion | Concurrency |

**inventory.Adjustment**
| Column | Type | Notes |
|--------|------|-------|
| AdjustmentId | uniqueidentifier | PK |
| ReasonCode | nvarchar(50) | Required |
| Comment | nvarchar(500) | |
| Status | nvarchar(30) | Draft/PendingApproval/Approved/Posted/Rejected |
| SourceDocumentType | nvarchar(50) | "Transfer" for INV-032 linkage |
| SourceDocumentId | uniqueidentifier | Linked TransferId |
| BranchId | uniqueidentifier | Branch isolation |
| CreatedAt | datetimeoffset | |
| UpdatedAt | datetimeoffset | nullable |
| RowVersion | rowversion | Concurrency |

**inventory.AdjustmentLine**
| Column | Type | Notes |
|--------|------|-------|
| AdjustmentLineId | uniqueidentifier | PK |
| AdjustmentId | uniqueidentifier | Plain Guid |
| ProductId | uniqueidentifier | Plain Guid |
| WarehouseId | uniqueidentifier | Plain Guid |
| LocationId | uniqueidentifier | Plain Guid |
| Qty | decimal(18,4) | Positive for in, negative for out |
| MovementType | nvarchar(30) | AdjustmentIn or AdjustmentOut |
| CreatedAt | datetimeoffset | |

**inventory.OpeningImport**
| Column | Type | Notes |
|--------|------|-------|
| OpeningImportId | uniqueidentifier | PK |
| Status | nvarchar(30) | Draft/Validated/Posted/Rejected |
| BranchId | uniqueidentifier | Branch isolation |
| CreatedAt | datetimeoffset | |
| UpdatedAt | datetimeoffset | nullable |
| RowVersion | rowversion | Concurrency |

**inventory.OpeningImportLine**
| Column | Type | Notes |
|--------|------|-------|
| OpeningImportLineId | uniqueidentifier | PK |
| OpeningImportId | uniqueidentifier | Plain Guid |
| ProductId | uniqueidentifier | Plain Guid |
| WarehouseId | uniqueidentifier | Plain Guid |
| LocationId | uniqueidentifier | Plain Guid — required by `StockMovementPoster.PostInternalAsync` StockBalance lock |
| Qty | decimal(18,4) | > 0 |
| UnitCost | decimal(18,2) | Opening cost |
| CreatedAt | datetimeoffset | |

### Migration
- New migration file: `20261126XXXXXX_A1TransferOrchestration.cs` (file only, NOT applied to dev DB)
- `Down`: drops exactly the 5 tables created in `Up`
- No seed data

---

## 5. Implementation Steps

### Step 1: Domain entities (Inventory.Domain)
Create `Transfer.cs`, `Adjustment.cs`, `AdjustmentLine.cs`, `OpeningImport.cs`, `OpeningImportLine.cs`. Explicit types, no `var`, no framework references.

### Step 2: DbContext (Inventory.Infrastructure.Data)
Add `DbSet<Transfer>`, `DbSet<Adjustment>`, `DbSet<AdjustmentLine>`, `DbSet<OpeningImport>`, `DbSet<OpeningImportLine>`. Configure tables in `inventory` schema, precision, check constraints.

### Step 3: Migration (Inventory.Infrastructure.Migrations)
Scaffold migration file. File only, not applied.

### Step 4: TransferOrchestrator (Inventory.Infrastructure)
- `CreateTransferAsync`, `ApproveTransferAsync`, `ShipTransferAsync`, `ReceiveTransferAsync`, `CancelTransferAsync`, `CloseTransferAsync`
- `ReceiveTransferAsync`: HOLDLOCK on Transfer row, re-read RemainingQty, before/after movement existence check, conditional ReceivedQty update
- Branch validation via `IWarehouseBranchResolver`
- Inter-branch fail closed
- Idempotency keys: `transfer:{TransferId}:ship`, `transfer:{TransferId}:receive:{N}`

### Step 5: AdjustmentOrchestrator (Inventory.Infrastructure)
- `CreateAdjustmentAsync`, `ApproveAdjustmentAsync`, `PostAdjustmentAsync`, `RejectAdjustmentAsync`
- INV-032 linkage: `SourceDocumentType="Transfer"`, `SourceDocumentId=TransferId`
- Duplicate prevention: check existing adjustment before creating
- Idempotency keys: `adjustment:{AdjustmentId}:line:{LineIndex}`

### Step 6: OpeningImportOrchestrator (Inventory.Infrastructure)
- `ValidateOpeningImportAsync` (dry-run), `PostOpeningImportAsync`
- Idempotency keys: `opening:{OpeningImportId}:line:{LineIndex}`

### Step 7: Unit tests (Inventory.UnitTests)
- `TransferTests.cs` — transitions, validation, RemainingQty, same/inter-warehouse
- `AdjustmentTests.cs` — transitions, line validation
- `OpeningImportTests.cs` — dry-run vs post

### Step 8: Integration tests (Inventory.IntegrationTests)
- `TransferOrchestrationTests.cs` — same-warehouse move, inter-warehouse lifecycle, multiple partial receipts, duplicate receipt, **concurrent receipts using separate ambient sessions**, receive exceeds shipped, shipping failure rollback, branch isolation, inter-branch fail closed, INV-032 shortfall adjustment, duplicate adjustment prevention
- `AdjustmentOrchestrationTests.cs` — posting, negative stock rejection, status transitions
- `OpeningImportTests.cs` — dry-run no movements, post creates movements

### Step 9: Validation
- `dotnet build` → 0 errors, 0 warnings
- Inventory unit + integration tests pass
- Full test suite passes
- Architecture tests pass
- `dotnet format --verify-no-changes` → exit 0
- No migrations applied to dev DB

---

## 6. Failure and Edge-Case Handling

| Scenario | Handling |
|----------|----------|
| Duplicate receive (same idempotency key) | Movement existence pre-check catches replay; PostAsync skipped; Transfer.ReceivedQty NOT incremented |
| Concurrent partial receipts | HOLDLOCK on Transfer row serializes; each re-reads RemainingQty; over-receipt rejected |
| Receive exceeds RemainingQty | Validated inside HOLDLOCK; rejected |
| TransferOut succeeds, crash before TransferIn | Transfer in In Transit; retry receive with same idempotency key |
| AdjustmentOut exceeds available stock | Poster throws INV-NEG; entire adjustment TXN rolls back |
| Close with un-reconciled shortfall | Rejected; must create Adjustment first |
| Second adjustment for same shortfall | Rejected; duplicate prevention check |
| Inter-branch transfer | Rejected; BRN-021 approval routing blocked on B1 |

---

## 7. Acceptance Criteria

| Criterion | Evidence |
|-----------|----------|
| Transfer full lifecycle | Unit + integration tests with INV-030 IDs |
| Same-warehouse atomic both legs | `INV_030_Transfer_SameWarehouse_LocationMove_Immediate` |
| Inter-warehouse source WAC preserved | `INV_030_Transfer_InterWarehouse_SourceWAC_Preserved` |
| Multiple partial receipts, no over-receipt | `INV_030_Transfer_MultiplePartialReceipts` |
| Duplicate receipt idempotency | `INV_030_Transfer_DuplicateReceipt_NoDoublePost` |
| Concurrent receipts don't exceed shipped | `INV_030_Transfer_ConcurrentReceipts_NoOverReceipt` |
| In-transit stock not available | `INV_031_Transfer_InTransit_StockNotAvailable` |
| Shortfall creates linked Adjustment | `INV_032_Transfer_Shortfall_CreatesAdjustment` |
| Duplicate adjustment prevented | `INV_032_Transfer_DuplicateAdjustment_Prevented` |
| Cannot close without reconciliation | `INV_032_Transfer_CloseWithoutAdjustment_Rejected` |
| Adjustment posting creates movements | `INV_040_Adjustment_PostsMovements` |
| Adjustment never below zero | `INV_040_Adjustment_NeverBelowZero` |
| Opening dry-run no movements | `INV_014_OpeningImport_DryRun_NoMovements` |
| Opening post creates movements | `INV_014_OpeningImport_Post_CreatesMovements` |
| Branch isolation | `BRN_012_Transfer_CrossBranch_Rejected` |
| Inter-branch fail closed | `BRN_021_Transfer_InterBranch_Rejected_UntilB1` |
| Idempotency no double post | `IDEM_Transfer_DuplicateKey_NoDoublePost` |
| INV-041 not implemented | No threshold approval code |
| WAC-07 not implemented | No reversal eligibility code |

## 8. Remaining Blockers

| Blocker | Impact | Resolution |
|---------|--------|------------|
| BRN-021 inter-branch approval routing | Inter-branch transfers fail closed in A1-7 | B1 / ADR-007 |
| INV-041 threshold approval | Auto-PendingApproval not implemented | B1 / ADR-007 |
| WAC-07 reversal eligibility | No movement reversal support | OD-03 owner decision |

## Self-Review Summary

- **INV-032 double-counting fixed**: No additional StockMovement for shortfall. Adjustment is audit-only. TransferOut/TransferIn imbalance correctly captures the loss.
- **Concurrent receiving fixed**: HOLDLOCK on Transfer row + re-read RemainingQty inside transaction + conditional ReceivedQty update based on movement existence check.
- **Idempotency fixed**: movement existence pre-check before `PostAsync` prevents ReceivedQty double-increment on replay; idempotency key prevents concurrent same-key calls.
- **Inter-branch fixed**: Fail closed explicitly; company-wide scope ≠ approval authority.
- **Architecture preserved**: No new module references, MOD-1/MOD-5 boundaries intact, no HTTP endpoints, no CQRS/MediatR.

**Plan status:** Ready for implementation.
