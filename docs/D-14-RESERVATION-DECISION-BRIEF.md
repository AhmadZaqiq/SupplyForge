# D-14 — Inventory Reservation Concurrency Strategy (Validation & Owner Decision Brief)

**Status:** DRAFT — **NOT approved, NOT accepted**. INV-020…026 remain Missing/Blocked. Draft code
exists on disk but is inert behind `Inventory:Reservation:Enabled` default OFF
(`src/Host/SupplyForge.Host/appsettings.json`). Acceptance requires owner sign-off on §13/§14 plus
the remediation items in the "Known defects of the draft" section (§15). No production behavior
change while the flag is OFF.

Scope: PRD **INV-020…027** and the **A3 "Sell & reserve"** gate (§11.2: *no over-reserve; cancel
releases reservation and credit*).

---

## 1. Executive summary

The recommended strategy is **Option 2+ — `UPDLOCK, ROWLOCK, HOLDLOCK` on the `StockBalance` key
range, identical to the existing single-writer (`StockMovementPoster`), with sorted lock acquisition
and the same retry discipline.** This is a **CONDITIONAL GO**: safe only after the prerequisites in
§11 are met and the owner signs off on the business questions in §13.

This revision adds: deterministic FIFO (§3), Reserved-cache integrity (§4), missing-row proof (§5),
deadlock recovery (§6), INV-027 priority verification (§7), same-branch default + cross-branch
exception (§8), and deterministic acceptance scenarios (§12).

---

## 2. Verified findings from actual source (file:line)

| Fact | Evidence |
|---|---|
| `StockBalance` PK = (`ProductId`,`WarehouseId`,`LocationId`); **`Reserved` column exists** (decimal(18,4), default 0, CHECK `0 <= Reserved <= OnHand`) | `Domain/StockBalance.cs:5-15`; `Migrations/D14Reservation.cs:14-22` |
| Availability subtracts `balance.Reserved`; `available = eligibleOnHand − reserved` | `AvailabilityCalculator.cs:60-71` |
| **Single writer**: every stock mutation goes through `StockMovementPoster.PostAsync` | `AdjustmentOrchestrator.cs:619`, `InventoryReceiptCommand.cs:53`, `OpeningImportOrchestrator.cs:179`, `PutAwayCommand.cs:53/77`, `SupplierReturnCommand.cs:56`, `TransferOrchestrator.cs:676/698/731/847` |
| Poster locks balance with **`UPDLOCK, ROWLOCK, HOLDLOCK`** (raw SQL) | `StockMovementPoster.cs:228` |
| Poster locks `ProductCost` with **`UPDLOCK, ROWLOCK, HOLDLOCK`** (after balance) | `StockMovementPoster.cs:274` |
| Poster **retries** on PK violation (2627/2601) + `DbUpdateConcurrencyException`, **keeps the claim** | `StockMovementPoster.cs:73-94, 340-347` |
| Missing-row concurrency tested & documented "HOLDLOCK serializes inserts; retry handles edge cases" | `StockMovementPostingTests.cs:497-529` |
| Ambient TXN: `BeginAsync` … `CommitAsync` (ADR-003) | `AdjustmentOrchestrator.cs:122,138` |
| Outbound paths check `newOnHand - existing.Reserved < 0` for Issue/TransferOut/AdjustmentOut; reservation consumption (`consumeReservation: true`) skips this check | `StockMovementPoster.cs:297` |
| `ReservationService` retries whole transaction on 1205 (`MaxDeadlockRetries = 5`); `StockMovementPoster` has **no** 1205 retry (gap) | `ReservationService.cs:50, 96`; grep: none in `StockMovementPoster.cs` |
| No branch query filter on `StockBalance`; branch enforced at app layer via `WarehouseId` | `InventoryDbContext.cs:111-115` |

---

## 3. FIFO correctness (deterministic, not lock-fairness)

**Two independent concepts — never conflate them:**

- **Balance-lock ordering** (deadlock avoidance): a request acquires its balance locks in a
  **stable ascending sort by (`ProductId`,`WarehouseId`,`LocationId`)**. This is *only* about lock
  acquisition order.
- **Reservation priority (FIFO)** (INV-022): determines **which demand receives stock first**. This
  is a property of the *demand queue*, **not** of which transaction wins a lock.

**Deterministic FIFO mechanism:**

1. Each reservation demand carries a **`Priority` = `SalesOrder.ConfirmedAt`** — the order's
   confirmation timestamp, set **exactly once at confirmation** and **immutable** thereafter. It is
   the **sole** priority timestamp. **Draft orders can enter the reservation/backorder queue** once
   confirmed (`SalesOrder.ConfirmedAt` is set at `SalesOrderService.cs:364`); until a D-14-approved
   Confirm exists, no reservation demand is created. (`SalesOrder.ConfirmedAt` exists:
   `SalesOrder.cs:49`.)
2. Allocation order is **`ORDER BY Priority ASC`**, with **stable tie-breakers**:
   `(Priority, SalesOrderId, SalesOrderLineId)` — all ascending. `SalesOrderId`/`SalesOrderLineId`
   are Guids, so the order is total and deterministic.
3. **Do NOT rely on SQL Server lock-acquisition fairness.** Lock fairness only decides which
   transaction *executes* first; it does not decide who *gets the stock*. FIFO is enforced by the
   allocation step: when stock is released (replenishment, receipt, release), the **oldest pending
   demand is satisfied first**.
4. **Older pending order beats a newer concurrent request:** if an older demand is backordered
   (pending) and a newer request arrives, the newer request **cannot jump ahead** — it may only
   reserve stock the older demand did not need, and any shortfall is appended **behind** the older
   demand in the queue. Concretely: `available_for_new = onHand − reserved − Σ(eligible older
   pending demand)`; the older pending demand is allocated first on any increase in `onHand`.

FIFO is therefore a **queue property**, fully decoupled from lock ordering.

### 3a. Backorder allocation (BackorderAllocator)

Every operation that **increases available stock** or **releases reserved capacity** must invoke the
**BackorderAllocator** in the **same balance-lock protocol and ambient transaction** as the stock
change. The allocator processes **older eligible pending demands before newer demands**
(`ORDER BY Priority, SalesOrderId, SalesOrderLineId`), up to the newly available quantity.

| Triggering operation | Path | Allocator action |
|---|---|---|
| **Goods receipt** | `InventoryReceiptCommand` → poster (Receipt, +OnHand) | allocate new on-hand to oldest pending |
| **Transfer In** | `TransferOrchestrator` receive (TransferIn, +OnHand at dest) | allocate at destination balance |
| **Positive adjustment** | `AdjustmentOrchestrator` (AdjustmentIn, +OnHand) | allocate new on-hand |
| **Applicable stock returns** | `SupplierReturnCommand` / Returns inbound (when authorized) | allocate returned on-hand |
| **Reservation cancellation / quantity reduction** | reservation release path (−Reserved) | re-allocate released capacity to oldest pending |

All five paths acquire the balance `HOLDLOCK` (sorted) and run inside one `BeginAsync…CommitAsync`
scope; the allocator's `Reservation` inserts/updates and `Reserved` cache deltas commit atomically
with the stock change. No path may increase `available` without running the allocator.

---

## 4. Reserved-cache integrity

- **`Reservation` rows are the authoritative ledger** (source of truth). `StockBalance.Reserved` is
  a **denormalized cache** maintained **in the same SQL transaction** as the `Reservation` insert/
  update, under the same `HOLDLOCK` on the balance.
- **Atomic update:** every reserve/release/consume/expire that changes `Reservation` also adjusts
  `StockBalance.Reserved` by the same delta, in one `SaveChanges` inside the ambient TXN. A crash
  rolls back both.
- **Invariant checks (DB-enforced):**
  - `CK_StockBalance_Reserved_NonNegative` (`Reserved >= 0`)
  - `CK_StockBalance_Reserved_Lte_OnHand` (`Reserved <= OnHand`)
  - `CK_Reservation_Qty_Positive` (`Qty > 0`)
- **Reconciliation:** a periodic/startup check (and a test) asserts
  `StockBalance.Reserved == Σ(active Reservation.Qty)` per balance; drift is an error (logged,
  fail-closed — never silently trusted).
- **Prevent non-reservation paths from consuming reserved stock:** the poster's outbound check is
  tightened from `newOnHand < 0` to **`newOnHand − Reserved < 0`** for `Issue`, `TransferOut`,
  `AdjustmentOut` (i.e., you cannot issue/transfer/adjust away stock that is reserved). This closes
  the current gap (`StockMovementPoster.cs:251-255`). Reservation consumption on dispatch is the
  *only* path that reduces `Reserved` (and it reduces `OnHand` and `Reserved` together, INV-026).
- **Dispatch-consumption ordering (verified against INV-026):** the tightened outbound check
  (`newOnHand − Reserved < 0`) must not block a dispatch that consumes reserved stock. Because
  dispatch reduces `OnHand` and `Reserved` by the **same** delta in the **same** ambient TXN, the
  expression `OnHand − Reserved` is **unchanged** by the consumption itself — so the check passes
  only if the `Reserved` decrement is applied **before** (or atomically with) the `OnHand` decrement
  inside the poster's balance `HOLDLOCK`. This ordering is an **implementation acceptance criterion**
  (§11b), not a design decision; it is called out so the future poster change is not misread as a
  contradiction of this section.

---

## 5. Missing balance rows (proof)

- **Unique index:** the `StockBalance` **primary key** (`ProductId`,`WarehouseId`,`LocationId`) is
  the unique clustered index that prevents duplicate balance rows.
- **Key-range locking:** `HOLDLOCK` on the `SELECT … WHERE ProductId=@p AND WarehouseId=@w AND
  LocationId=@l` takes a **range lock** over the key interval, so a concurrent **first insert** of
  an absent balance row is blocked (phantom) — the second transaction waits and then sees the
  inserted row.
- **Fail-closed:** an absent balance ⇒ `OnHand = 0` ⇒ `available = 0` ⇒ any positive reservation
  fails. Reservation **never inserts** a balance row, so it cannot create the first-insert race; the
  poster (receipt/opening) is the only creator and uses `HOLDLOCK` + PK-violation retry.
- **Receipt-created rows cannot over-reserve:** a receipt that creates a balance commits under
  `HOLDLOCK`; a concurrent reservation either (a) ran before the commit and failed (available 0), or
  (b) runs after and sees the committed `OnHand`. There is no interleaving where a reservation reads
  a partially-created balance. The PK + retry converts any residual 2627/2601 race into a serial
  retry.

---

## 6. Deadlock recovery

- **Bounded 1205 retries:** on SQL Server **error 1205** (deadlock victim), retry the **entire
  transaction** from the beginning (new `BeginAsync`), up to a fixed bound (e.g. 5) with backoff.
- **Never retry a statement inside an aborted transaction:** a 1205 victim's transaction is already
  rolled back by SQL Server; the retry must re-open a fresh ambient TXN and replay the whole
  operation (claim → locks → allocate → audit/outbox → commit).
- **Preserve idempotency:** the idempotency claim is **kept** across retries (same key); replay after
  a successful commit returns the original result (IDEM-03). A terminal (non-1205, non-PK) failure
  releases the claim (IDEM-03/05), matching the poster.
- **Ambient correctness:** the retry wraps the `BeginAsync…CommitAsync` scope, not individual
  `SaveChanges`.

---

## 7. INV-027 priority — verified against the PRD

`docs/prd/05-03-inventory-INV.md:43` states verbatim: **`INV-027 (P2) Expiry; multi-warehouse split
lines.`** INV-027 is therefore **P2 in the authoritative PRD** — keeping it P2 is **not** a
downgrade. Expiry (sweeper) and multi-warehouse split lines are **out of P1 scope**; the P1
reservation design must not depend on them. (No P1 requirement is being downgraded.)

**INV-027 is not an unresolved business decision and requires no owner approval** — it is simply
**deferred to P2**. It must not appear on the owner checklist.

---

## 8. Branch scope for reservation

- **Default: same-branch.** A selling branch may reserve stock **only** in warehouses belonging to a
  branch the caller can access (`IBranchGuard.RequireAccess`, BRN-011/012). The reservation records
  the **selling branch** and the **stock branch** (warehouse's branch).
- **Cross-branch exception (explicit, owner-approval required):** reserving another branch's stock
  requires a dedicated permission (analogous to `finance.payment.cross_branch`), is **audited**, and
  is **not** the default. Until such a permission is approved, cross-branch reservation is
  **rejected**. This mirrors the Finance cross-branch payment rule (FIN-047) and MOD-9.

---

## 9. Corrected locking protocol (core)

For a reservation request over lines L1…Ln:

1. Resolve `WarehouseId → BranchId`; enforce `IBranchGuard.RequireAccess` (BRN-011/012); reject
   cross-branch unless the dedicated permission is granted (§8).
2. Acquire locks on the **existing** `StockBalance` rows for all lines, **sorted ascending by
   (`ProductId`,`WarehouseId`,`LocationId`)**, via
   `SELECT * FROM inventory.StockBalance WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE ProductId=@p AND WarehouseId=@w AND LocationId=@l`.
3. Compute `available = OnHand − Reserved − blocked(eligible-location rule)` per line
   (`blocked` from location type, matching `AvailabilityCalculator`).
4. Allocate to the **oldest pending demand first** (§3 FIFO), then this request; partial ⇒ reserve
   available, backorder remainder (INV-023).
5. Persist `Reservation` rows + `Reserved` cache delta + audit + outbox in **one ambient TXN**.
6. `CommitAsync`; on **1205** retry the whole TXN (§6); on PK/concurrency retry keeping the claim.

---

## 10. Required schema (on approval — not implemented)

- **`Reservation`**: `Id, SalesOrderId, SalesOrderLineId, ProductId, WarehouseId, LocationId,
  SellingBranchId, Qty, Status` (`Unpicked/PartiallyPicked/Picked/PartiallyConsumed/Consumed/
  Released/Expired`), `Priority` (= `SalesOrder.ConfirmedAt`, set once, immutable), `CreatedAt`,
  `ExpiresAt`, `RowVersion`.
- **`StockBalance.Reserved`** decimal(18,4) cache + CHECKs (§4).
- Indexes: `Reservation (ProductId, WarehouseId, Status, Priority)` for FIFO; unique
  `(SalesOrderLineId, Status)` where applicable; `StockBalance` PK unchanged.
- Expiry sweeper (INV-027, P2) — optional/deferred for P1.

---

## 11. Design approval vs implementation acceptance (separated)

### 11a. Design decisions requiring OWNER approval (block design sign-off)
These are the only items the owner must approve **before** the design is accepted:
1. **Option 2+** locking protocol (`UPDLOCK,ROWLOCK,HOLDLOCK`, sorted, 1205 retry).
2. **FIFO** = `SalesOrder.ConfirmedAt` (set once, immutable) + tie-break `(SalesOrderId, SalesOrderLineId)`.
3. **Partial reservation + backorder** behavior (INV-023) and the BackorderAllocator triggers (§3a).
4. **`StockBalance.Reserved` cache** + reconciliation invariant.
5. **Same-branch default** and **cross-branch permission** policy.

### 11b. Implementation acceptance criteria (do NOT block design approval)
These are how a future implementation is *accepted*; they are **not** prerequisites for approving
the design:
- Reservation entities + `StockBalance.Reserved` cache + file-only migration + CHECKs.
- Outbound poster check tightened to `OnHand − Reserved ≥ 0` (§4).
- 1205 whole-transaction retry implemented.
- Deterministic SQL Server integration tests (§12) pass.
- Global lock order (balances ascending, then `ProductCost`) enforced in code.

> The design is **CONDITIONAL GO**: approvable once §11a is signed off; the §11b items are the
> definition of done for the implementation that follows approval.

---

## 12. Deterministic acceptance scenarios (real SQL Server, no timing races)

Use **two independent `DbContext`s** + a `TaskCompletionSource` gate to force ordering:

1. **FIFO — older pending beats newer concurrent:** onHand=5; older demand (Priority t0) reserves 5
   and is backordered for 3; a newer demand (t1) arrives; on a +5 receipt the **older** is satisfied
   first, the newer gets only the remainder. Assert allocation order by `Priority`.
2. **FIFO independent of lock fairness:** two requests with opposite priorities but opposite lock
   order; assert the **older Priority** wins stock regardless of which acquired its lock first.
3. **Two concurrent reservations, existing balance** (10, reserve 6+6): gate the first inside its
   `HOLDLOCK`; the second blocks/fails; final `Reserved ≤ 10`.
4. **Two concurrent reservations, absent balance:** both fail (available 0); no `Reservation` rows.
5. **Reservation vs goods receipt (balance insert):** serialized; no over-reserve; exactly one balance.
6. **Reservation vs adjustment-out / transfer-out:** poster refuses to consume reserved stock
   (`OnHand − Reserved ≥ 0`); assert no negative available.
7. **Reservation vs dispatch consume:** consume reduces `OnHand` and `Reserved` together; no negative.
8. **Reserved-cache reconciliation:** after mixed reserve/release/consume, assert
   `Reserved == Σ(active Reservation.Qty)`; force drift ⇒ invariant error.
9. **Opposite-order multi-product** (A,B) vs (B,A): both complete, no deadlock (sorted acquisition).
10. **Partial + backorder:** onHand=5, request 8 ⇒ reserve 5, backorder 3.
11. **Duplicate idempotency:** same key twice ⇒ one reservation, replay identical.
12. **Deadlock (1205) recovery:** force a 1205 victim; assert whole-TXN retry keeps the claim and
    succeeds once; no double reservation.
13. **Branch isolation:** same-branch default; cross-branch rejected without permission; out-of-scope
    ⇒ 404/403, no reservation.
14. **Cancel / quantity-reduce release + re-allocation (INV-025, §3a):** an order with a backordered
    remainder is cancelled (or its qty reduced); the released capacity is re-allocated to the
    **oldest** pending demand in the same ambient TXN; assert `Reserved == Σ(active Reservation.Qty)`
    and that no newer demand jumped ahead.
15. **Pick transition (INV-024):** reserve 5 (unpicked), pick 3 ⇒ `Unpicked=2, Picked=3`, Storage
    on-hand 2, Staging 3, `available=0`; the picked-reserved quantity stays linked to the reservation
    until dispatch or release; assert no unit is double-counted across unpicked/picked.
    **Deferred in D14-ACCEPT-1 (2026-12-10):** picking is a Fulfillment operation (`FUL-010`) and the
    Fulfillment module is empty; the SAL-041/D-14 consumption wiring was not approved for this
    increment. Recorded here and in the test file — scenario 15 is exercised when Fulfillment lands.

---

## 15. Known defects of the draft (must be remediated before D-14 acceptance)

| # | Defect | File:line | Impact |
|---|--------|-----------|--------|
| 1 | **Lock-ordering inversion → SQL 1205 deadlock.** The poster locks a single balance (`StockMovementPoster.cs:265-268`) then calls the allocator which locks ALL balances for `(ProductId, WarehouseId)` (`BackorderAllocator.cs:43-46`), including the one the poster already holds. Two concurrent posters for different locations of the same product+warehouse deadlock: TXN1 holds A wants B, TXN2 holds B wants A. D-14 §9's sorted-lock protocol does NOT cover this inversion. | `StockMovementPoster.cs:265-268`, `BackorderAllocator.cs:43-46`, `StockMovementPoster.cs:314-316` | Deadlock (1205) under concurrent inbound posting on the same product+warehouse. |
| 2 | **Allocator runs on every stock increase even with zero Backorder rows.** Takes the wide all-balances lock unconditionally, contending with legacy posting for no benefit when `Reserved == 0` everywhere. | `StockMovementPoster.cs:314-316` | Unnecessary lock contention; deadlock risk (defect #1). |
| 3 | **Outbound reserved-stock check correctness when Reserved > 0 is unverified.** The check `newOnHand - existing.Reserved < 0` (`StockMovementPoster.cs:297`) is correct when `Reserved == 0` (legacy-identical) but has no test coverage for `Reserved > 0` outbound refusal. | `StockMovementPoster.cs:297` | Potential over-issue of reserved stock when D-14 is ON. |
| 4 | **`consumeReservation` path skips the poster's outbound check.** `ReservationService.ConsumeOnceAsync` decrements `Reserved` before posting the Issue movement with `consumeReservation: true`, which skips the `OnHand − Reserved ≥ 0` check. | `ReservationService.cs:ConsumeOnceAsync` (~344-376), `StockMovementPoster.cs:297` | Potential negative available stock if Reserved is misaligned. |

Remediation required before D-14 acceptance:
- Gate the allocator call behind `Inventory:Reservation:Enabled` (done — flag default OFF).
- When ON, acquire the wide all-balances lock **before** the single-row balance lock, in sorted order, for all 8 poster callers.
- Add 1205 whole-transaction retry to every `StockMovementPoster.PostAsync` caller path.
- Add deterministic ON-mode deadlock repro test (un-skipped, green).

## 13. Owner approval required (design decisions only)

1. **Approve D-14 strategy** = Option 2+ (`UPDLOCK,ROWLOCK,HOLDLOCK`, sorted, 1205 retry).
2. **FIFO** = `SalesOrder.ConfirmedAt` (set once at confirmation, immutable; Drafts never queue);
   tie-break `(SalesOrderId, SalesOrderLineId)`.
3. **Partial + backorder** (INV-023): remainder backordered to Sales, not auto-cancelled; approve the
   BackorderAllocator triggers (§3a).
4. **`Reserved` denormalized cache** + reconciliation invariant.
5. **Same-branch default**; **cross-branch** permission policy (default reject; gated + audited).

> **INV-027 is not a business decision.** It is **P2** in the authoritative PRD
> (`05-03-inventory-INV.md:43`) and is simply **deferred** (expiry / multi-warehouse split out of P1
> scope). It requires **no owner approval**.

**Recommendation: CONDITIONAL GO** — the design is approvable once §13 is signed off; the §11b items
are the implementation definition of done. Until approval, **no reservation code**; Sales exposes
availability as a read-only hint and never confirms an order.

---

## 14. Final owner approval checklist (business/design decisions only)

- [ ] Approve **Option 2+** locking protocol (`UPDLOCK,ROWLOCK,HOLDLOCK`, sorted, 1205 retry).
- [ ] Approve **FIFO** = `SalesOrder.ConfirmedAt` (once, immutable) + tie-break `(SalesOrderId, SalesOrderLineId)`.
- [ ] Approve **partial reservation + backorder** (INV-023) + BackorderAllocator triggers.
- [ ] Approve **`StockBalance.Reserved` cache** + reconciliation invariant.
- [ ] Approve **same-branch default** and **cross-branch** permission policy.

*Implementation acceptance criteria (entities, migration, outbound poster change, 1205 retry, passing
integration tests) are defined in §11b and do not block design approval.*

---

## 16. Implementation record — D14-ACCEPT-1 (2026-12-10)

Owner approved §13 items (1)–(5): Option 2+ sorted `UPDLOCK` wide locks + whole-TXN 1205 retry;
FIFO by `SalesOrder.ConfirmedAt` (immutable) + `(SalesOrderId, SalesOrderLineId)` tie-breaks;
partial reservation + backorder; `Reserved` cache invariant; same-branch default, cross-branch
rejected. INV-027 remains P2 (deferred, §13 note). Implementation acceptance (§11b) executed as:

- **WORK 1 (defects #1/#2):** `StockMovementPoster` takes the wide sorted balance lock
  (`ORDER BY ProductId, WarehouseId, LocationId`, balances before `ProductCost`) before the
  single-row lock when Qty > 0, flag ON, and a pending backorder exists for the
  product+warehouse; `BackorderAllocator`/`ReservationService.LockBalancesAsync` lock in the
  same sorted order. Legacy OFF-path unchanged.
- **WORK 2 (defect #2):** shared `SupplyForge.Shared.Data.DeadlockRetry` (predicate-based, 5
  attempts, 10–50 ms backoff). Every poster-caller TXN owner replays the WHOLE operation on a
  genuine 1205 — `ReservationService` Reserve/Release/Consume, `AdjustmentOrchestrator`,
  `OpeningImportOrchestrator`, `TransferOrchestrator` Ship/Receive, Inbound `GoodsReceiptService`,
  `SupplierReturnService`, `PutawayService`. Attempt 0 runs in the ambient scope (same-context
  caller semantics unchanged); only replays run fresh-scope, with branch scope propagated
  (`BranchScopePropagation`). Rolled-back idempotency claims re-claim on replay.
- **WORK 3/5 tests (7 new, deterministic — lock-manager polling, no sleeps):** §12.2
  `D14_Integration_ReceiptToOtherWarehouse_NotBlockedByLock`; §12.5
  `D14_Integration_ReceiptVsReserveRace_NoOverReserve`; §12.6/defect #3
  `INV_020_Integration_TransferOutRefusesReservedStock` + `INV_020_Integration_IssueRefusesReservedStock`;
  §12.8 drift leg `D14_Integration_Reconcile_DetectsForcedDrift` (corruption bounded by
  `CK_StockBalance_Reserved_Lte_OnHand`: Reserved 7 vs Σactive 4); §12.9
  `D14_Integration_ConcurrentReceiptsWithBackorder_NoDeadlockFifo`; §12.12
  `D14_Integration_ForcedDeadlock1205_RetrySucceedsOnce` (real 1205 lock cycle; SQL sort order
  discovered in-test so the cycle is guaranteed). Pre-existing coverage kept, not duplicated:
  §12.1/3/4/6 (adjustment-out)/7/10/11/13/14. §12.15 deferred (see §12 above).
- **WORK 4 (defect #4):** `ConsumeOnceAsync` fails closed — throws on `Reserved < qty` (cache
  drift) or `OnHand < qty`; decrement no longer clamped.
- **Verify (2026-12-10):** build 0/0; format verify exit 0; ArchitectureTests 22/22;
  `AllMigrationsApplyFromScratchTests` 1/1; `scripts/test-all.sh` exit 0 — **1092/1092** (17
  projects); Inventory Integration **187/187 ×3 consecutive**; throwaway-DB leaks dry-run
  **0 before → 0 after**. Logs `/tmp/test-run-100…115-*.txt`.

**Not approved / not done in D14-ACCEPT-1:** flipping `Inventory:Reservation:Enabled` ON by
default (remains OFF); any migration created/applied or existing migration edited; SAL wiring
(SAL-041); Fulfillment (§12.15); OD-05/ADR-019; ADR-007; B-12.
