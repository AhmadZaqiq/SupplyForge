# SupplyForge — Handoff (read this first)

Written: 2026-11-16. Last updated: 2026-12-08. Put this file at `docs/HANDOFF.md` in the project.
If you are an AI picking this work up: read this file fully, then follow section 10. Do not assume any step in section 2 "Pending" has been done. Check the disk.

## 1. What the owner is doing

The owner is building **SupplyForge**, a modular-monolith backend (.NET 10) for the goods lifecycle (supplier → purchase → receipt → stock → sale → shipment → invoice → payment → report), using **OpenCode** as the coding agent, inside **VS Code**, on **Ubuntu**.

Work done so far was **setup, not coding**. The goal was to make OpenCode load the right context on demand:
- a reusable engineering knowledge library (`my-ai-knowledge/`, written by the owner),
- a large PRD (~122 KB, ~30K tokens) that was **split verbatim into 34 section files** so the agent reads only what a task needs,
- a project `AGENTS.md`, an `opencode.json`, and two slash commands that tie it together.

Owner preferences: informal, short and concrete. Code, config and project files stay in English. The library assumes an early-career developer with solid fundamentals: explain trade-offs briefly, skip tutorials.

## 2. Status

### Current handoff (refresh at every handoff; read before any edit)
- Last refreshed: 2026-12-09T22:30:26Z
- Active agent: none
- Last commit on `main`: `4161e1f` (not merged; `main` is 4 commits behind `1c4656d`)
- Current branch: `fix/d14-inert-by-default` at **commit `99b57f1`** (`docs: refresh handoff and completion audit (2026-12-09)`, parent `89b6833`). Working tree: B1-CLOSEOUT changes only, uncommitted (no commit/push/migration without owner approval).
- Branch `fix/plt-032-failclosed`: at `1c4656d` (`feat: B1 Finance invoice generation + B2 Finance AP/AR depth, Procurement A2, Inbound module`), not merged to `main`.
- Branch `wip/checkpoint-2026-12-08`: at `1c4656d` (created from `fix/plt-032-failclosed` HEAD).
- Build: **0 errors / 0 warnings** — verified 2026-12-09 (B1-CLOSEOUT)
- **Stabilization pass (2026-12-03):** fixed the PlatformCore.IntegrationTests CI failure (52/142 → 142/142), fixed all 28 build warnings, implemented the 5 missing cross-module contract providers, expanded migration coverage to all 7 modules, repaired `scripts/test-all.sh` and `.github/workflows/ci.yml`. See §2a.
- Tests run locally (2026-12-09, B1-CLOSEOUT), all 17 projects run sequentially via `scripts/test-all.sh`, total **1043/1043 passed**, exit 0 (PlatformCore.IntegrationTests 154/154 — no timeout this run):
  - **Unit tests: 478/478 passed** (Finance 173, Procurement 57, Inbound 75, PlatformCore 77, Inventory 49, MasterData 24, Sales 12, Shipping 11) + **Architecture 22/22**
  - **Integration tests: 543/543 passed** on real SQL Server throwaway DBs (Finance 76, Procurement 19, MasterData 56, PlatformCore 154, Inbound 36, Inventory 179, Sales 18, Shipping 5)
- **B1-CLOSEOUT (2026-12-09, uncommitted on `99b57f1`):** FIN-027 fixed — `ProcessGenerationAsync` AwaitingInvoice audit action is now `InvoiceGenerationAwaitingInvoice` (was the misleading `InvoiceGenerationSucceeded`), the dead post-assignment Succeeded guard is removed, and the invariant lives on `InvoiceGeneration.MarkSucceeded()` (throws if `CustomerInvoiceId` is null; +2 unit tests). IDEM-05 — Process/Retry now claim via `TryClaimOrReplayAsync` wait-and-replay (was InProgress exception) + deterministic DMV-blocking integration test `IDEM_05_ProcessGeneration_ConcurrentSameId_WaitsAndReplays_NoException` (real PlatformSharedServices store; passed 4/4 isolated runs). Docs only elsewhere: no code path sets `InvoiceGenerationStatus.Failed` (FIN-037/038/039 Failed handling is test-reachable only) and Retry reuses the `process:{id}` key — both recorded in `docs/B1-PROGRESS.md` §4 and the FIN-020 owner brief (`docs/OWNER-DECISIONS-REVIEW.md` §7, incl. the DB-CHECK-for-Succeeded question and the process/retry retention side-effect: replay path uses the real store's 72h default instead of the previous 7-day retention-aware claim; Create/Skip unchanged). T4 doc truth-ups in this file + `AGENTS.md` (reservation tests not skipped / `Enabled=true`; `ReservationDisabledTests` in Inventory.IntegrationTests; no deadlock-repro test exists — OPEN D-14 item; approval wording: per-document Option B gating implemented, no generic approval engine, ADR-007 Proposed; Sales built through confirm credit path; ADR accepted/proposed/nonexistent lists). Baseline before B1-CLOSEOUT: Finance 171 unit / 75 integration. `AllMigrationsApplyFromScratchTests` 1/1 passed; no migration created/applied. **T5 HANDOFF-cut proposal was delivered in the session report only and NOT applied (owner approval pending).**
- **Prior session (2026-12-08) verification:** `dotnet build` 0/0; `dotnet format --verify-no-changes` clean; **Inventory.UnitTests 49/49 passed** (re-measured 49/49 again in the 2026-12-09 full run above); **4 `ReservationDisabledTests` pass** (D-14 OFF behavior; they live in `tests/Inventory.IntegrationTests/ReservationDisabledTests.cs`, not UnitTests). All 8 modules' migrations apply from scratch.
- Format: clean (`dotnet format SupplyForge.slnx --verify-no-changes --no-restore` exit 0)
- Migrations: **no migration applied to the shared dev DB** — all migrations file-only. Verified all 7 modules apply from scratch on an empty SQL Server DB with no pending model changes (`AllMigrationsApplyFromScratchTests`, NFR-050). Finance migrations: `20261202174242_B1B1InitialFinance`, `20261202215423_B1B2FinanceReconciliationReport`, `20261202215818_B2B1FinanceSupplierInvoices`, `20261202223809_B2B2FinanceSupplierInvoiceLineMatch`, `20261202234201_B2B3FinanceCreditNotes`, `20261203000804_B2B4FinanceSupplierPayments`, `20261203190820_B2B5FinanceSupplierReturnExpectation`, `20261203214828_B2B6FinanceCreditExposure`. All in `finance` schema.
- **B1 Invoice domain layer complete** (FIN-027, FIN-028, FIN-029a, FIN-037, FIN-038, FIN-039 implemented): Finance.Contracts, Finance.Domain, Finance.Infrastructure projects created; InvoiceGenerationService (CreateFromDispatchAsync, ProcessGenerationAsync (sets `AwaitingInvoice`, not `Succeeded`, when no `CustomerInvoiceId` is linked; `Succeeded` requires `CustomerInvoiceId != null` per the `InvoiceGeneration.MarkSucceeded()` entity guard, B1-CLOSEOUT), SkipGenerationAsync with `finance.invoice.skip` permission check (rejects `Succeeded` rows), RetryGenerationAsync with `finance.invoice.generate` permission check) with idempotency (IDEM-01..05), outbox, branch guard, audit; ReconciliationJobService + ReconciliationWorker (BackgroundService) for FIN-039 reconciliation job; FinanceDbContext with global query filter + write-scope enforcement; IInvoiceGenerationQuery + InvoiceGenerationQueryService for FIN-037 monitoring queue; IInvoiceReconciliationQuery + InvoiceReconciliationQueryService for FIN-039 reconciliation query; ServiceCollectionExtensions registers FinanceDbContext + services + consumer + queries + ReconciliationJobService + AddHostedService<ReconciliationWorker>; PermissionCodes: FinanceInvoiceSkip, FinanceInvoiceGenerate; ShipmentDispatchedConsumer moved to Host.Integrations. 42 unit tests passing. AwaitingInvoice has no exit path; FIN-020 must add AwaitingInvoice → Succeeded when CustomerInvoiceId is linked.
- **B2 AP/AR depth** (FIN-001, FIN-002, FIN-003, FIN-004, FIN-040, FIN-007, FIN-010…014 implemented): SupplierInvoice entity (Status: Draft/Matched/Mismatch/Approved/PartiallyPaid/Paid/Disputed/Cancelled, PoId, ReceiptId, BranchId), SupplierInvoiceLine entity (MatchStatus, IsPriceMatch, IsQtyMatch, MatchReason, PoLineId, ReceiptLineId), unique index on (SupplierId, InvoiceNumber) per FIN-002, check constraint on valid statuses, DbSets + branch-scope filter + write enforcement in FinanceDbContext, migrations `B2B1FinanceSupplierInvoices` + `B2B2FinanceSupplierInvoiceLineMatch` + `B2B3FinanceCreditNotes` + `B2B4FinanceSupplierPayments` (file-only). FIN-003 ThreeWayMatchService: MatchInvoiceAsync compares each invoice line against PO line price (within tolerance) and accepted received qty (within tolerance), sets per-line MatchStatus/IsPriceMatch/IsQtyMatch/MatchReason and overall invoice Status. FIN-004 SupplierInvoiceStatusService: enforces valid state transitions with permission checks, branch isolation, audit, ambient transaction. FIN-040 SupplierBalanceQueryService: computes outstanding balance per supplier aged into buckets (current, 1–30, 31–60, 61–90, 90+). FIN-007 CreditNoteService: CreditNote/CreditNoteLine entities, Create/Apply/Void operations, FIN-CALC-13 cap (credit notes ≤ invoice total), permission checks (finance.creditnote.create/apply/void), branch isolation, audit. FIN-010…014 SupplierPaymentService: RecordPaymentAsync (date, method, reference, amount, RecordingBranchId, idempotency, duplicate warning), AllocatePaymentAsync (allocate across invoices, partial payments, unallocated remainder, cross-branch permission), ReversePaymentAsync (never delete, reversal entry with reason), FIN-CALC-14/15/16 caps. 8 unit + 5 integration tests for FIN-003; 24 unit + 8 integration tests for FIN-004; 13 unit + 5 integration tests for FIN-040; 24 unit + 6 integration tests for FIN-007; 31 unit + 10 integration tests for FIN-010…014. All passing on SQL Server.

**Decision-readiness package (2026-12-06, documentation only — no code, no approval granted):** drafted five missing ADRs as **Proposed** (none Accepted): ADR-011 (SEC-40 narrowed to logo; SEC-50/INT-005 → P2), ADR-013 (dispatch stays billable — Q-14 resolution), ADR-014 (base currency USD scale 2 — records in-force default), ADR-015 (PO cancel/revised → Inbound expected delivery), ADR-016 (PRC-055 invoiced counter dormant from A2, Finance increments at B2). ADR-007 (approval engine) reviewed; evidence current. ADR-017…020 deliberately **not** drafted — they encode genuinely-open owner decisions (OD-02/03/05/07) and drafting them would invent decisions. New `docs/DECISION-ROADMAP.md` ranks independent decisions (approve first: 007/014/013/015/011/016) vs the chained D-14→Fulfillment→Dispatch→Shipping→CustomerInvoice path, and records that **B3 Reporting is P1B, fully specified, and NOT owner-blocked** (future milestone after B1/B2 data). No requirement status changed to Complete/Accepted. Build/format/tests unaffected (docs only).

**IDEM-06 reliability fix + SEC-12 IDOR completion (2026-12-06, P1A):** **(1) IDEM-06 flakiness root-caused and fixed.** `IDEM_06_ConcurrentReclaim_DeletesEachExpiredRowOnce` intermittently failed with a SQL Server 1205 deadlock: two concurrent `CleanupExpiredAsync` sweeps each run a set-based `ExecuteDelete` over the same `(Status, ExpiresAt)` range, take shared locks then upgrade to exclusive, and SQL Server picks one as the victim. The production `CleanupExpiredAsync` had **no deadlock handling** (the single-instance worker masked it by catching + retrying next poll, but the concurrent-sweep contract was not honoured). Fix: `CleanupExpiredAsync` now retries the whole sweep on 1205 (bounded, 5 attempts, 10–50 ms backoff) — each sweep is its own implicit transaction (the worker uses a fresh scope per sweep, no ambient TXN), so the winner already deleted the row and the loser's retry observes zero rows: each row is still deleted exactly once. Verified stable **10/10** isolated runs + full PlatformCore 154/154. **(2) SEC-12 IDOR foreign-branch leg completed** for the first branch-owned resource (Sales Order): `SEC_12_IDOR_ForeignBranch_CannotReadOrMutateSalesOrder` proves a foreign-branch user cannot read (global query filter → null, no existence leak) or confirm/cancel/edit (branch guard → 404) an order, while the owning branch can. **(3) OUT-01…07 matrix corrected** Partial→Complete (outbox columns + dispatcher + dead-letter + manual retry were already complete; the "columns incomplete" note was stale). Full suite **1028/1028**; build 0/0; format clean; migrations-from-scratch pass.

**A3 Sales Confirmation + credit reservation integration (2026-12-06, P1A, DRAFT — uncommitted, not a completion claim):** `SalesOrderService.ConfirmAsync` / `CancelAsync` implemented on the real ambient transaction (Sales + Finance + Platform Core + Master Data enlisted, MOD-TXN-01): SAL-031 status Draft→Confirmed→Cancelled; SAL-032 confirm requires valid lines + an address + an Active customer; SAL-060 atomic credit reservation at commit via `IReserveCredit` (MOD-12) with a decline blocking confirmation; SAL-024 `ConfirmedAt` set once and immutable; SAL-052 (credit part) cancel-with-reason releases the reservation via `IReleaseCredit` (MOD-14); PLT-073a order number allocated on confirm (`IDocumentSequence`). New `SalesOrder.ConfirmedAt` (nullable, immutable after set) + EF mapping + migration `20261206173112_SalesConfirm` (file-only, verified from scratch). **Real fix:** `AmbientDbSessionFactory` is now **reentrant** — a nested `BeginAsync` (e.g. Finance credit called from inside Sales confirm) joins the caller's transaction instead of opening a second connection; only the owner commits/rolls back, so the credit reservation and the order update are atomic. Tests: 11 Sales integration (`SalesConfirmIntegrationTests`, real SQL Server) — success, over-limit block, no-address reject, inactive-customer reject, idempotent replay, **concurrent same-key confirm (exactly one credit reservation, IDEM-05)**, branch isolation, **SEC-12 IDOR foreign-branch read/mutate denial**, ConfirmedAt immutability, cancel credit release, atomic rollback when a later step fails; Sales integration 7→18. **Intentionally NOT implemented (blocked, see `docs/SALES-CONFIRM-DECISION-BRIEF.md`):** SAL-041 stock reservation (needs D-14 §14 owner sign-off + Decision Register acceptance); SAL-061 authorized credit override (needs OD-05 + ADR-019 acceptance); Sales-side backorder system-of-record (open question). Build 0/0; format clean; all modules' migrations apply from scratch; full suite 1028/1028 (IDEM-06 flakiness fixed).

### 2a. Stabilization pass (2026-12-03, uncommitted on top of `1c4656d`)

Goal: bring the existing repo to a verified, internally consistent state before new features. No new features, no A3/Sales. No commit/push/migration without owner approval.

**Defects fixed:**
1. **PlatformCore.IntegrationTests 52/142 failure (CI root cause).** `SupplyForge.Host` could not start: `ThreeWayMatchService` → `IAcceptedQtyQuery` → `AcceptedQtyQueryService` required `InboundDbContext`, which was **not registered** in `AddSupplyForge`. Fixed by registering `InboundDbContext` (per-module `__EFMigrationsHistory`) **and** enlisting it in `AmbientDbSessionFactory` so it participates in the ambient transaction (MOD-TXN-01/04). Result: 142/142.
2. **28 build warnings → 0.** CS0105 duplicate usings (5 Inventory IT files), CS0618 obsolete `HasCheckConstraint` (moved into `ToTable` lambdas in `InboundDbContext` + `FinanceDbContext`), CS8767 nullability (FakeAuditWriter), CS8602/CS8629 nullable derefs (tests).
3. **5 missing cross-module production providers implemented + registered** (were only fakes in tests): `IInventoryReceiptCommand` → `InventoryReceiptCommand`, `IPutAwayCommand` → `PutAwayCommand`, `IPurchaseOrderReceiptUpdate` → `PurchaseOrderReceiptUpdate`, `IProductQuery` → `ProductQuery`, `IIncomingProjectionQuery` → `IncomingProjectionQuery`. `IAcceptedQtyQuery` was already real. Inbound domain services (GoodsReceipt/Inspection/Putaway/Discrepancy/ExpectedDelivery) registered in the Host.
4. **Migration coverage expanded** from 4 → 7 modules (added Procurement, Inbound, Finance) in `AllMigrationsApplyFromScratchTests`; verified all apply from scratch on an empty DB with no pending model changes.
5. **`scripts/test-all.sh`** now covers all **17 projects** (was 7; Shipping unit+integration added in STEP 1); **`.github/workflows/ci.yml`** now includes Inbound + Finance unit and integration (was missing both; Shipping added in STEP 1).

**Verification:** build 0/0; `scripts/test-all.sh` 907/907 (440 unit + 467 integration); NFR-050 migration test passes for all 7 modules.

**A2 supplier returns added (2026-12-03, INB-039…042):** `SupplierReturn`/`SupplierReturnLine` entities, `ISupplierReturnCommand` + `SupplierReturnCommand` (Inventory outbound movement), `SupplierReturnService` (create/ship/confirm/close/cancel + `SupplierReturnPosted` outbox event for Finance), migration `A2B11InboundSupplierReturns` (file-only), 11 unit + 4 integration tests. Registered in Host. This closes the last unblocked P1A A2 requirement (PRC-060 is reporting-only, deferred to B3).

**INB-042 Finance consumption added (2026-12-03):** new `SupplierReturnPostedConsumer` (Host) → `SupplierReturnExpectationService` (Finance) records exactly one `SupplierReturnExpectation` per supplier return (idempotent IDEM-03, audited, branch-safe BRN-010, ambient TXN MOD-TXN-01). New `finance.SupplierReturnExpectation` table + migration `B2B5FinanceSupplierReturnExpectation` (file-only). Fixed a real camelCase→PascalCase JSON binding defect in the consumer (contract test caught it). Tests: 5 Finance unit + 4 Finance integration (real SQL Server) + 2 consumer-contract. INB-042 now **Complete**; the credit-note auto-creation ambiguity is recorded as an owner brief in `docs/OWNER-DECISIONS-REVIEW.md` §6 (manual FIN-007 path is the implemented default). INB-043 (supplier rejection reporting) remains Missing/deferred to B3.

**FIN-041 credit exposure + atomic reserve/release added (2026-12-03, MOD-11…15 base path):** new `CustomerCreditExposure` + `CreditReservation` entities, `CreditExposureService` implementing `ICreditExposureQuery`/`IReserveCredit`/`IReleaseCredit` (atomic check-and-set, fail-closed TD-3, idempotency IDEM-01…05, Version concurrency token, typed rejection OverLimit/Overdue/Blocked). New `ICustomerQuery` contract + `CustomerQuery` provider (Finance reads credit limit via contract, MOD-4). Migration `B2B6FinanceCreditExposure` (file-only). Tests: 9 Finance unit + 6 Finance integration (real SQL Server, incl. concurrent reserve no-over-reserve). The override path (SAL-061/OD-05/ADR-019) remains a blocked owner decision and is **not** implemented.

**FIN-045…052 cross-branch payment rules completed on the AP side (2026-12-03, TD-8 default):** `SupplierPaymentService` already enforced FIN-046 (immutable `RecordingBranchId`), FIN-047 (allocate + recording-branch scope; same-branch invoice-owning-branch access; cross-branch `finance.payment.cross_branch`), FIN-048 (unallocated on payment), FIN-049 (404 `BranchNotFoundException` / 403), FIN-052 (AP mirror). Closed three PRD gaps: (1) **FIN-047 detailed cross-branch audit** — per-allocation audit with actor, payment id, invoice id, both branches, correlation id (PLT-040/043); (2) **allocation idempotency** — optional non-breaking `idempotencyKey` on `AllocatePaymentAsync`; (3) **concurrency translation** — `DbUpdateConcurrencyException` translated to a domain `InvalidOperationException`. No new migration. The AR/customer-payment side (FIN-045…049 primary) lands with FIN-030 (no `CustomerPayment` service yet) — not a business-decision blocker.

**FIN-045…052 independent-review remediation (2026-12-04):** an independent code review raised four findings, all fixed and verified. **(P1 authorization bypass)** the `AlreadyCompleted` idempotency path returned allocations before any branch/permission check — authorization (payment recording-branch access, `finance.payment.allocate`, per-invoice branch + cross-branch permission) is now validated BEFORE the claim, so a replay can never leak allocations to an unauthorized caller. **(P2 over-allocation race)** the invoice `RowVersion` was insufficient when status stayed `PartiallyPaid` — a per-invoice `UPDLOCK+ROWLOCK` (acquired in stable sorted order via `AcquireInvoiceLocksAsync`, held for the ambient transaction) now serializes every open-balance change across allocation, reversal, and credit-note apply/void (`CreditNoteService`), and the invoice `RowVersion` is advanced on EVERY allocation as an optimistic backstop. **(P3 idempotency compliance)** IDEM-02 key scoped by operation+user+payment (`BuildAllocationIdempotencyKey`); IDEM-03 exact original allocation result persisted as the response snapshot and replayed (`ReplayAllocationsAsync`); IDEM-05 concurrent same-key requests wait and replay via the new `IIdempotencyStore.TryClaimOrReplayAsync` default (no InProgress rejection); a begin-transaction failure releases the claim so it cannot stick InProgress. **(P4 test quality)** audit assertions verify actor type/id, branch metadata and a non-null correlation id; a dedicated `ConcurrencyThrowingContext` test proves `DbUpdateConcurrencyException` → `InvalidOperationException` translation with no persisted allocation; deterministic real-SQL-Server concurrency tests (partially-paid invoice open 400, two payments of 300 each, exactly one wins, total 900 ≤ 1000) and an IDEM-05 replay test. Tests: 8 Finance unit + 3 Finance integration. `IIdempotencyStore` gained a backward-compatible `ResponseSnapshotJson` on the claim result and a default `TryClaimOrReplayAsync` (no implementer broke). Full suite 933/933 at that point (now **949/949** after FIN-030 below); build 0/0; format clean; all 7 modules' migrations apply from scratch. FIN-045…052 is now **Complete** on the AP side with this evidence.

**FIN-030 AR customer payments — record/reverse core (2026-12-04, P1B):** new `CustomerPayment` + `CustomerPaymentReversal` entities and `CustomerPaymentService` implementing FIN-030 manual recording (amount > 0, method, reference, customer; immutable `RecordingBranchId` = recorder's branch per FIN-046; `finance.payment.record` permission; branch-scope guard; idempotency scoped `customer-payment:{userId}:{customerId}:{key}` with IDEM-02/03/05 wait-and-replay; FIN-013 duplicate warning; transactional; `DbUpdateConcurrencyException` → domain `InvalidOperationException`) and FIN-014 reversal (never deletes, idempotent no-op, records `CustomerPaymentReversal` with actor/reason). EF mappings (decimal(18,4), rowversion, check constraints, indexes, unique idempotency key, branch query filter); DI registered; migration `B2B7FinanceCustomerPayments` (file-only, verified). Tests: 10 Finance unit + 4 Finance integration (incl. IDEM-05 concurrent same-user/same-key exactly-one-row). **Allocation to a `CustomerInvoice` is NOT implemented** — FIN-020's `CustomerInvoice` entity does not exist (Finance `InvoiceGenerationService` TODO line 187/189), so the allocate portion is blocked pending an owner brief on FIN-020. Full suite **949/949** at that point; build 0/0; format clean; all 7 modules' migrations apply from scratch.

**IDEM-06 idempotency retention + reclamation (2026-12-05, P1A):** `IdempotencyKey` gained a nullable `ExpiresAt` (set at claim time = now + retention; NULL = never reclaim, fail-safe); `TryClaimWithRetentionAsync(key, hash, retention)` default interface method (fakes inherit the delegating default; the real store overrides it) sets the expiry, while the default `TryClaimAsync` path uses the 72-hour default; `InvoiceGenerationService` now claims dispatch→invoice keys with a 7-day retention (IDEM-06/07). New `IIdempotencyCleanup.CleanupExpiredAsync(batchSize)` does a single set-based conditional delete of `Completed` rows whose `ExpiresAt` has elapsed (never touches InProgress; concurrent sweeps delete each row once; bounded batch). Host registers `IIdempotencyCleanup` + an `IdempotencyCleanupWorker` background sweeper. Migration `A1_IdempotencyKeyExpiresAt` (file-only, adds `ExpiresAt` + `(Status, ExpiresAt)` index). Tests: 8 PlatformCore integration (72h default, ≥7d dispatch→invoice, not-before-expiry, in-progress survives, null-expiry never reclaimed, concurrent reclaim once, snapshot replay, rollback + cancellation). Full suite **970/970**; build 0/0; format clean; all 8 modules' migrations apply from scratch.

**NFR-011 no-double-invoice concurrency test + requirement-matrix reconciliation (2026-12-05, docs+test only):** verified the remaining unblocked P1 work is already implemented and corrected four stale `Partial` rows in `docs/OWNER-DECISIONS-REVIEW.md` to `Complete` with production-code evidence — **PLT-071** (outbox `BranchId/CausationId/CorrelationId/Version/OccurredAt/AttemptCount/NextAttemptAt/ClaimedAt/ClaimId` + `AddOutboxDispatcherColumns`/`AddOutboxClaimId` migrations + `OutboxDispatcher` retry/backoff/dead-letter + manual-retry endpoints, OUT-01…07), **FIN-005** (`SupplierInvoiceStatusService.ValidateTransition` requires `overrideMismatch && reason` for Mismatch→Approved; `FinanceInvoiceApprove` gate), **FIN-029a** (`SkipGenerationAsync` reason+comment+`finance.invoice.skip`+audit, terminal), **NFR-011** (new deterministic real-SQL-Server test). Added `NFR_011_Integration_ConcurrentCreateFromDispatch_NoDoubleInvoice` to `InvoiceGenerationIntegrationTests`: a **deterministic gate** (no timing assumptions) — tx1 inserts the row and stays OPEN holding the FIN-028 unique `DispatchId` key (`await t1` is the gate); t2 then attempts the same DispatchId on tx2 and is asserted to block (`t2.IsCompleted == false`); committing tx1 releases the lock so t2 fails with unique-constraint 2627 (`DbUpdateException`); exactly one row exists. `try/finally` rolls back and disposes both contexts/transactions on failure. No reservation code, no A4, no FIN-020 `CustomerInvoice`, no migration. Verified: build 0/0; full suite **977/977** (457 unit + 22 arch + 498 integration; Finance 167+71, Inventory 45+159, PlatformCore 77+150, Inbound 75+36, MasterData 24+56, Procurement 57+19, Sales 12+7); `dotnet format --verify-no-changes` exit 0; `AllMigrationsApplyFromScratchTests` pass. One transient Inventory concurrency flake under load (13m16s) cleared on clean rerun (159/159) — no Inventory code changed, no test weakened. **ADR-013/014/015/016 are "Not drafted" (files missing) — only ADR-001…006/008/009 accepted; the next feature milestone is blocked on owner decisions (D-14, OD-05, Q-E, OD-04, ADR-007, ADR-013/015/016, A4/B3).**

**NFR-011 hardened to DMV-level blocking proof (2026-12-06):** replaced the `t2.IsCompleted` scheduling check with **observed SQL Server blocking** — a separate monitor connection polls `sys.dm_exec_requests` (bounded 15s timeout, 25ms poll, never a fixed sleep) until it sees a request whose `blocking_session_id == SPID(tx1)` and `wait_type LIKE 'LCK%'`; only then is tx1 committed, and t2 is asserted to fail with SQL **2601/2627** on the **DispatchId** index (the actual number is captured from the inner `SqlException`). SPIDs are read via `SELECT @@SPID` on the same connection/transaction. **10/10 consecutive runs pass.** No production code changed.

**A4 SHP-001 carrier master (2026-12-06, P1A):** new `Shipping` module (Domain/Contracts/Infrastructure) — the only D-14-independent A4 requirement (all FUL and SHP-010…032 need reservation/dispatch). `Carrier` company-wide master (name, unique immutable code, service levels, contact, tracking URL pattern, active, `IntegrationType` Manual in P1 — automated adapters P2, credentials never present in P1); `CarrierService` create/update (permission `shipping.carrier.manage`, unique-code check after the idempotency claim with claim release on rejection, idempotent IDEM-01…05, audit, ambient transaction) + `CarrierQueryService` (`ICarrierQuery`); `ShippingDbContext` (`shipping` schema, unique `IX_Carrier_Code`, `IsActive` index); migration `A4B1InitialShipping` (file-only, verified from scratch). Registered in Host DI + `AmbientDbSessionFactory` + solution. Tests: 11 unit + 5 integration (incl. unique-index rejection via raw inserts). **Detected and FIXED pre-existing MOD-TXN-01 gap (2026-12-06): `SalesDbContext` was NOT enlisted in `AmbientDbSessionFactory`** — see the MOD-TXN-01 note below. Full suite **997/997**; build 0/0; format clean; all 8 modules' migrations apply from scratch. **Next feature milestone is blocked on owner decisions (D-14, OD-05, Q-E, OD-04, ADR-007, ADR-013/015/016 not drafted, A4/B3).**

**MOD-TXN-01 Sales ambient-transaction fix (2026-12-06, defect fix):** confirmed by code inspection that `SalesDbContext` was missing from the `AmbientDbSessionFactory` context list in `ServiceCollectionExtensions.AddSupplyForge`, so Sales writes ran on their own connection/transaction (auto-committed by `SaveChangesAsync`) while the idempotency claim + audit ran in the ambient transaction — **not atomic** across modules (MOD-TXN-01/04 violation; an ambient rollback would leave an orphan Sales order). Fix: enlisted `SalesDbContext` in the factory (one line). Added `tests/PlatformCore.IntegrationTests/SalesAmbientTransactionTests.cs` (4 real-SQL-Server tests): Sales+PlatformCore share one connection; commit persists order+audit together; **rollback leaves no order and no audit row** (the decisive proof — without the fix the order would survive); dispose-without-commit rolls both back. No production behavior changed beyond the enlistment. Full suite **997/997**. **Reconciliation note:** this requirement is **MOD-TXN-01** (ambient transaction), **not PLT-013** (password reset expiring single-use link — a separate, still-pending item awaiting its own migration approval). MOD-TXN-01 was marked Complete while Sales was not enlisted; that was incorrect and is corrected here — the defect existed and is not hidden.

**A3 Sales foundation — draft Sales Order (2026-12-05, P1A):** new `Sales` module (`SupplyForge.Sales` / `.Contracts` / `.Infrastructure`) with `SalesOrder` + `SalesOrderLine` + `SalesOrderStatus` (SAL-030/031), `SalesDbContext` (branch-scoped, `sales` schema, query filter + fail-closed write guard), `SalesOrderService.CreateDraftAsync` (SAL-030: customer via `ICustomerQuery`, selling-branch guard BRN-011, per-line price snapshot from `Product.DefaultPrice` SAL-020, tax-exclusive line math FIN-CALC-05/06/09 rounded half-away-from-zero, non-zero discount rejected SAL-022/OD-04, idempotent IDEM-03) and `SalesOrderQueryService` (`ISalesOrderQuery`). MasterData.Contracts extended: `ProductDto.DefaultPrice`, new `ITaxRateQuery`, `ICustomerQuery.GetCustomerAsync` (default method); real providers `TaxRateQuery` + updated `ProductQuery`/`CustomerQuery` registered. Migration `A3B1InitialSales` (file-only). Tests: 9 Sales unit + 4 Sales integration (persistence, tax-exclusive math, branch isolation, idempotent replay). **Confirm is intentionally NOT implemented** — blocked on stock reservation (INV-021/D-14) and credit override (SAL-061/OD-05/ADR-019); a Draft is never presented as confirmed. Full suite **970/970** at that point; build 0/0; format clean; all 8 modules' migrations apply from scratch.

**A3 Sales completion — draft retrieval, line management, availability (2026-12-05, P1A):** `ISalesOrderQuery.GetSalesOrderDetailAsync` returns the full order + lines (SAL-030); `SalesOrderService.UpdateDraftLinesAsync` replaces a Draft's lines and re-prices from current master data (SAL-050, Draft-only, branch guard, idempotent, RowVersion backstop); `ISalesAvailabilityQuery` / `SalesAvailabilityQuery` re-exposes Inventory's public `IAvailabilityQueryService` buckets (SAL-033/040) as a read-only order-entry hint — never fabricating a reserved quantity. CI (`.github/workflows/ci.yml`) and `scripts/test-all.sh` now include Sales UnitTests + IntegrationTests (15 projects, sequential). D-14 reservation concurrency brief prepared (`docs/D-14-RESERVATION-DECISION-BRIEF.md`) — **no reservation code** until owner approval. Tests: 12 Sales unit + 7 Sales integration. Full suite **976/976**; build 0/0; format clean; all 8 modules' migrations apply from scratch.

**Known limitation (documented, not a defect):** Inbound has **no HTTP endpoints** in the Host (service-layer only; B-12 permission-matrix owner decision deferred). The new providers are registered and the Host boots, but Inbound is not yet reachable over HTTP.


**D-14 reservation -- DRAFT implementation NEUTRALIZED by feature flag default OFF (2026-12-07/08, committed at `89b6833` and `7c0145c`):** The working draft (Inventory `Reservation`/`StockBalance.Reserved`/`Backorder`/`IReservationCommand`/`ReservationService`/`BackorderAllocator`/migrations `D14Reservation`+`D14Backorder`) is now **inert behind `Inventory:Reservation:Enabled = false`** in `appsettings.json`. When OFF: `IReservationCommand` resolves to `DisabledReservationCommand` which throws `ReservationDisabledException` on every call; `StockMovementPoster` skips `BackorderAllocator.AllocateAsync` entirely (no wide lock, no poster->allocator lock-ordering 1205 deadlock risk). The flag default is OFF; D-14 is NOT accepted; INV-020...026 remain Missing/Blocked. D-14 acceptance requires the five 14 owner sign-offs plus the remediation items in `docs/D-14-RESERVATION-DECISION-BRIEF.md` 15 (sorted wide-lock acquisition before single-row lock for all 8 poster callers, 1205 whole-TXN retry for every poster caller, a deterministic ON-mode deadlock repro test — **which does not exist yet; OPEN D-14 remediation item** (the Unit `DeadlockRetryTests` use an injected deadlock predicate; they are not a real-SQL-Server deadlock repro)). Tests: **4 `ReservationDisabledTests`** in `tests/Inventory.IntegrationTests/ReservationDisabledTests.cs` (Reserve/Release/Consume throw, goods receipt does not invoke allocator) + **16 reservation ON-mode integration tests** in `tests/Inventory.IntegrationTests/ReservationIntegrationTests.cs` (**not skipped** — no `Skip` attribute; they run with `Enabled = true`, verified 2026-12-09). Build 0/0; format clean; all modules' migrations apply from scratch.

**Owner decisions still open (unchanged):** ADR-007 (INV-041 approval; also INB-001 approval path), ADR-011, ADR-013, ADR-014, ADR-015 (INB-004/005), ADR-016, ADR-017/OD-02 (INB-006/INV-064), ADR-020/OD-07 (INV-065), B-12 (Finance/Inbound HTTP endpoints), Q-E (null branch scope). **Q-C is Accepted** (Decision Register §8, 2026-11-24 — `IsCompanyWide` on `platform.User`, column present). **INB-042 credit-note auto-creation scope** is a non-blocking owner brief (`docs/OWNER-DECISIONS-REVIEW.md` §6); the notification/consumption contract is implemented. See `docs/Decision Register.md`.

| Item | State |
|---|---|
| PRD split into `docs/prd/` (34 files + `INDEX.md`) | Done. Verified: concatenating the parts reproduces the original line by line, and all 817 requirement-ID occurrences are preserved |
| Project `AGENTS.md`, `opencode.json`, `.opencode/commands/{slice,req}.md` | Written and in use. Both `AGENTS.md` files load in current sessions; the slash commands exist but were not exercised in the last session |
| `docs/prd/INDEX.md` (slice → files table, ID prefix → file table, token sizes) | Written by an AI from PRD §11.2. It is a navigation aid, not requirements. Review the slice table |
| Library `my-ai-knowledge/AGENTS.md` patched (2 lines: library root + "open files with Read tool") | Done. The root line now reads `/home/ahmad/SupplyForge/my-ai-knowledge/`; verified no `D:/` remains |
| OpenCode loads the library rules through `instructions` | **Verified** in live sessions (library rules present in session instructions) |
| `ADR/`, `docs/Decision Register.md` | **Present.** ADR-001…006, 008, 009 drafted and **Accepted by the owner 2026-11-16**. Decision Register created. ADR-007 exists as **Proposed** (ADR/ADR-007.md; owner acceptance pending — not accepted). The implemented approval behaviour is per-document Option B gating in the Transfer/Adjustment orchestrators (INV-041 threshold route to PendingApproval); there is **no generic approval engine** (no `ApprovalPolicy`/`ApprovalStep`/`ApprovalRequest`/`ApprovalDecision` types in `src/`, verified 2026-12-09). ADR-011 and ADR-013–016 exist as **Proposed**; ADR-010 and ADR-012 **do not exist**. `adr-review-report.md` reflects the acceptance |
| `SF.png` | **Missing.** The owner will add it later; references stay as they are |
| Application code | **M0 + A0 foundations + A1-1…A1-11.** (detailed in `docs/A1-PROGRESS.md` §5–§11) **PLUS committed on `main` (`4161e1f`):** A2-1b Procurement (PRC-001/PRC-002) + per-document Option B approval gating (INV-041; no generic approval engine — ADR-007 Proposed, not accepted) **PLUS committed on `fix/plt-032-failclosed` (`3504e0d`, NOT merged to main):** PLT-032 bypass fix (`CreatedByUserId` set at creation in `CreateTransferAsync`/`CreateAdjustmentAsync`, not overwritten in `SubmitForApprovalAsync`), fail-closed on missing `ProductCost` (both `SubmitForApprovalAsync` → `PendingApproval`), Procurement CI steps, docs |

| `docs/DATABASE-GUIDE.md` (increment **D0**, updated by **A1-3**) | **Done 2026-11-23; A1-3 update 2026-11-24.** All **58+ tables** across 7 modules (14 `platform`, 15 `master_data`, 3 `integrations`, 14 `inventory` incl. D-14, 8 `finance`, 1 `shipping`) — migration-defined schema; dev DB application status unverified (Q-C pending) — one sentence of purpose, key columns and relationships each — plus one Mermaid ER diagram per module, a "life of a login request" walkthrough naming every table it touches, 2 example rows for each of the main tables (incl. `Supplier`/`Customer`/addresses), and a glossary that defines every term at first use. Read-only test-parallelism investigation recorded in §12. **Docs only: no source, test or config changed by D0** |
| **A1-4 Part 1 (warehouses + locations)** | **Done 2026-11-24 (committed 93b28c0).** Entities `Warehouse`, `StorageLocation`, `LocationType`; port `ILocationDeactivationGuard` + public placeholder guard; migration file `20261124181017_A1WarehousesLocations`; 7 unit + 12 integration tests on throwaway DBs; build 0/0; 249/249 ×2 verified; format clean. **Committed and pushed.** |
| Git | Initial commit on `main`; owner-approved publish to `https://github.com/AhmadZaqiq/SupplyForge` (2026-11-18). The earlier "do not commit for now" instruction is superseded |
| Pre-quota checkpoint workflow | **Done.** `scripts/quota-status.sh` reads the official `GET /api/experimental/usage/limits`. On this machine it exits **3 (unknown)** — signed in to workspace `Personal`, but no Go meters and no budgets, so **no number is guessed**; the fallback trigger is a usage-limit response from the provider. `scripts/checkpoint.sh` runs verify → `git status` + full diff → explicit-path staging → secret/artifact guards → both-HANDOFF guard → commit → push (never force) → `ls-remote` SHA proof. Docs `docs/pre-quota-checkpoint.md`; commands `/quota`, `/checkpoint`. Verified 2026-11-19: `--verify-only` PASS (11.4 s); `--dry-run` staged exactly the intended files; **live run pushed `94b1263` and `ls-remote` matched the local SHA**. That run also exposed a real bug — bash `test` compares `[ "$x" != VERIFIED* ]` **literally**, so the success branch was skipped and a verified push was reported as a failure; fixed with `case` and locked in by `scripts/checkpoint-selftest.sh` (**19/19**: every guard plus the SKIPPED / VERIFIED / failed-push branches, in throwaway repos with a local bare `origin`). Still code-reviewed only, not executed: exit 10/20 (no meter data exists on this machine) and exit 7 (branch behind origin). Detail: section 11 |

**A1-4 Part 1 done 2026-11-24** (warehouses + storage locations: entities, mappings, migration **file only** `20261124181017_A1WarehousesLocations`, unit + 12 integration tests on throwaway DBs; build 0/0; full suite green ×2; **committed and pushed as 93b28c0**; Part 2 branch scope not started). Pending, in order: **D0 documentation + read-only investigation closed 2026-11-23** (`docs/DATABASE-GUIDE.md`; parallelism findings in §12; **docs only — no source, test or config changed**) → **A0-9 login-enumeration hardening closed 2026-11-23** (`3270b93`) → **R0 repository tidy-up closed 2026-11-23** (`8dbf1ab`) → **A1-3 partners + shared master closed 2026-11-24** (DB-first working style: plan → owner approval → code → tests → docs) → **A1-4 Part 1 committed 2026-11-24 (93b28c0); Part 2 next after Q-E** …A1-9 per `docs/A1-PROGRESS.md` §1 (A1-1/A1-2 committed in `704b665`). Owner decisions still open before their slices: **ADR-007** (approval engine → the INV-041 gate item), **ADR-011** (logo-upload gate item), **OD-03/TD-5** (WAC reversal eligibility), PLT-013 migration approval, Q-5 email-in-P1 before B4, **Q7 placement of MD-003 (proposal: A1-9 — awaiting the owner, `docs/A1-PROGRESS.md` §1b)**. **B4/DM-3 is settled:** the owner accepted Guid surrogate keys on 2026-11-24 (Decision Register **PA-18**, DM-3 amendment). Q-3 branch codes/names are placeholders until answered.

## 3. Environment

- OS: Ubuntu. VS Code installed from the official `.deb` (this adds Microsoft's apt repository, so updates arrive through apt).
- Project folder: assumed `~/SupplyForge`. Verify with `pwd`; it may differ.
- OpenCode is run from the VS Code integrated terminal. The VS Code extension (`sst-dev.opencode`) installs itself the first time `opencode` runs there. It shares the open tab/selection with OpenCode. Per its docs it does **not** render diffs by itself; diffs come from git via VS Code's Source Control panel.
- OpenCode docs say there are V1 and V2 versions with differences (for example the permission syntax). Check `opencode --version` before changing permission config.

## 4. What is on disk

```
SupplyForge/
├─ opencode.json                  instructions: ["my-ai-knowledge/AGENTS.md"] → always-on rules
├─ AGENTS.md                      project rules: stack, architecture, reading protocol, stop-and-ask
├─ .opencode/commands/
│   ├─ slice.md                   /slice A2  → reads the right PRD files, proposes a plan, waits
│   ├─ req.md                     /req INV-014 → grep + read only the section, no edits
│   ├─ quota.md                   /quota → scripts/quota-status.sh, report the exit code
│   └─ checkpoint.md              /checkpoint → guarded pre-quota checkpoint sequence
├─ scripts/
│   ├─ quota-status.sh            official OpenCode usage-limit query (exit 0/10/20/3)
│   ├─ checkpoint.sh              verify → inspect → stage explicit paths → guards → commit → push → prove
│   └─ checkpoint-selftest.sh     19 guard/regression cases in throwaway repos (run after editing checkpoint.sh)
├─ my-ai-knowledge/               the owner's library (generic, reusable)
│   ├─ AGENTS.md                  17 always-on rules + loading index (task → file)
│   ├─ general/                   principles, security, testing, git-workflow, observability-and-operations
│   ├─ workflows/                 discovery, planning, implementation, debugging, review, verification, release-and-incident
│   ├─ expertise/                 DOTNET_ENGINEERING, CLEAN_ARCHITECTURE, SOLID_AND_DI, WEB_API, API_SECURITY,
│   │                             EF_CORE, SQL_SERVER_TSQL, DOCKER, DOTNET_TESTING, ASPNET_CORE_CONFIG_AND_LOGGING
│   ├─ templates/                 discovery-report, implementation-plan, decision-record, bug-report, review-report, project-AGENTS
│   ├─ evals/smoke-tests.md       run after changing the library
│   └─ README.md, SOURCES.md
├─ README.md                      architecture overview + runbook (NFR-061/062)
├─ src/                           Host + Modules + Shared
│   └─ Modules/                   built: PlatformCore, Integrations, MasterData, Inventory, Inbound, Procurement, Finance, Sales, Shipping
│       ├─ Inventory/             built (A1-5 ledger + WAC + A1-7 documents + A1-8 availability/replenishment): stock movements, balances, WAC, transfers, adjustments, opening imports, availability query, replenishment service + worker
│       ├─ Procurement/           built (A2): purchase orders, RFQs, quotes, side-by-side comparison, expected date history, direct PO threshold
│       ├─ Inbound/               built (A2): expected deliveries, goods receipt, inspection, putaway, discrepancies, supplier returns
│       ├─ Finance/               built (B1+B2): InvoiceGeneration + InvoiceGenerationAttempt + SupplierInvoice + SupplierInvoiceLine + ReconciliationReport + ReconciliationMismatch + SupplierReturnExpectation + SupplierInvoiceLineMatch + CreditNote + SupplierPayment + CustomerPayment + CustomerCreditExposure + CreditReservation (finance schema); domain services for create/process/skip/retry with permission checks, reconciliation job (ReconciliationJobService + ReconciliationWorker BackgroundService), monitoring query, reconciliation query; branch guard, audit, idempotency; FIN-003 ThreeWayMatchService (MatchInvoiceAsync compares invoice lines against PO price + accepted qty within tolerance, sets per-line match status and overall invoice status; mocks IPurchaseOrderLineQuery + IAcceptedQtyQuery cross-module contracts)
│       ├─ Sales/                 built (A3 foundation + draft + confirm credit path; SAL-041 stock reservation blocked on D-14)
│       ├─ Fulfillment/           empty (.gitkeep only; A4 core)
│       ├─ Shipping/              built (A4 SHP-001 only): Carrier master
│       └─ Reporting/             planned, not built (B3)
├─ tests/                         ArchitectureTests, PlatformCore.UnitTests, PlatformCore.IntegrationTests, MasterData.UnitTests, MasterData.IntegrationTests, Inventory.UnitTests, Inventory.IntegrationTests, Inbound.UnitTests, Inbound.IntegrationTests, Procurement.UnitTests, Procurement.IntegrationTests, Finance.UnitTests, Finance.IntegrationTests
├─ docs/
│   ├─ HANDOFF.md                 this file
│   ├─ A0-PROGRESS.md             increment log: status + evidence
│   ├─ A1-PROGRESS.md             A1 plan, owner blockers B1–B4, A1-1/A1-2/A1-3 evidence
│   ├─ pre-quota-checkpoint.md    quota triggers, checkpoint sequence, guards
│   ├─ Decision Register.md, adr-review-report.md
│   └─ prd/
│       ├─ INDEX.md               start here for requirements
│       ├─ 00-how-to-use.md … 13-open-questions.md, appendix-a/b/c   (verbatim PRD parts)
│       └─ _archive/              old single-file PRD. Never read it
└─ ADR/                           expected: ADR-001 … ADR-016 accepted, 017–019 proposals (not provided yet)
```

PRD part files are named by section: `05-03-inventory-INV.md` is §5.3, `06c-financial-calculation-rules.md` is §6.6, and so on. Section numbers and requirement IDs are unchanged, so cross-references still work.

## 5. How context loading works (the mechanism)

1. `opencode.json` → `instructions` loads `my-ai-knowledge/AGENTS.md` into every session. The project `AGENTS.md` at the root is loaded by OpenCode as the project rules file. Both are combined.
2. OpenCode does **not** follow file paths mentioned inside those files. Everything else is read **on demand** by the agent with its Read tool, guided by the index tables and the reading protocol. That is why both files tell the agent to open matching files and to report which files it read.
3. The PRD is never placed in `instructions` (too big). The agent reads `docs/prd/INDEX.md`, then `00-how-to-use.md`, then the **Core set** (~8K tokens: 00, 03, 04a, 04b, 04c, 06a, 02b), then the slice files. One requirement at a time: `grep -rn "INV-014" docs/prd/`, then read around the hit. Grouped ranges: `appendix-c-id-aliases.md`.
4. Precedence: the owner's explicit request and safety constraints → project instructions (PRD, ADRs, project `AGENTS.md`) → library rules. The library's default architecture (Clean Architecture layers) is **overridden** by the PRD's modular-monolith rules (library rule 4 allows this).

## 6. Command cheat sheet (Ubuntu)

Install or update VS Code:
```bash
sudo apt update && sudo apt install -y wget git
cd ~/Downloads
wget -O code.deb https://update.code.visualstudio.com/latest/linux-deb-x64/stable   # ARM: replace x64 with arm64
sudo apt install -y ./code.deb
# later updates:
sudo apt update && sudo apt install --only-upgrade code
```

Prepare the project:
```bash
unzip -o ~/Downloads/SupplyForge-opencode-setup.zip -d ~/        # merges into ~/SupplyForge
cd ~/SupplyForge
mkdir -p docs/prd/_archive ADR
mv SupplyForge-PRD-v0_8-AI.md docs/prd/_archive/                  # keep a backup, not at project root
sed -i "s|D:/SupplyForge/my-ai-knowledge/|$PWD/my-ai-knowledge/|" my-ai-knowledge/AGENTS.md
git init && git add -A && git commit -m "baseline"
cp ~/Downloads/HANDOFF.md docs/HANDOFF.md
```

Run:
```bash
cd ~/SupplyForge
code .          # then Ctrl+` for the integrated terminal, and type: opencode
```

Inside OpenCode: `/slice A0` … `/slice B4`, `/req <ID>`, plus this project's `/quota` (read the usage limit) and `/checkpoint` (run the safe pre-quota checkpoint, section 11). Built-ins include `/undo`, `/redo`, `/share`, `/help`. **Do not run `/init`**: it generates an `AGENTS.md` and this project already has a curated one.

VS Code shortcuts (OpenCode extension): `Ctrl+Esc` open OpenCode in a split terminal, `Ctrl+Shift+Esc` new session, `Alt+Ctrl+K` insert a file reference like `@File#L37-42`. `Ctrl+Shift+G` opens Source Control (diffs).

## 7. Project essentials (so you rarely need to open the whole PRD)

- Stack: C#, .NET 10, ASP.NET Core Web API, EF Core 10, SQL Server, xUnit with real SQL Server integration tests, Docker Compose, GitHub Actions, OpenAPI. Not by default: microservices, Redis, RabbitMQ, MediatR, CQRS frameworks (MOD-8; needs an ADR).
- One company (singleton config, `BranchId` on data, no speculative `CompanyId`), **three seeded branches** (seed, not a schema maximum). Single base currency in P1. API-first.
- Modules own their tables. Cross-module reads through public query contracts; writes through public commands or events via the outbox (hybrid sync + async, no broker). Only Inventory posts stock movements. Only Finance owns amounts and credit exposure. Sales never reads Finance tables (acyclic: Sales → Finance by query contract, Finance → Sales by events only). Reporting is event-only.
- Stock leaves on-hand at **dispatch** (D-4). Customer invoices are generated at dispatch, per dispatch, in a separate transaction with a separate status (D-5, D-22, FIN-027). WAC costing in P1. No Picking location type. Invoice PDF is P2. AI is P2/P3 only.
- 404 vs 403 policy: BRN-011…014 (`02b-users-roles-branches.md`).
- Invariants that always apply: §6.1, §6.3 (negative stock), §4.1–4.2, §4.3 (credit reservation), §4.5 (idempotency, transactions, outbox), BRN-011…014.
- Traceability: put the requirement ID in test names (NFR-051) and in commit/PR titles.

Slices (PRD §11.2; files per slice in `docs/prd/INDEX.md`):
A0 Foundations · A1 Master + Inventory core · A2 Buy & receive · A3 Sell & reserve · A4 Fulfil & dispatch · A5 Money stub (optional, **default skip**, TD-6/PA-17) · B1 Invoice generation · B2 AP/AR depth · B3 Thin insight · B4 Hardening. P2/P3 requirements are never implemented unless the owner says so.

Stop and ask (PRD §0 rule 3), do not decide: text marked `NEEDS OWNER APPROVAL`; `OD-n` items; anything depending on proposed ADR-017…019; `Open-PO` questions without a default. If a `TD-n` default or a `Default` in §13.1 exists, implement the default. If an ADR or Decision Register entry a requirement relies on was not provided, ask; do not invent the mechanism.

## 8. Known issues and traps

1. **Path:** the delivered `my-ai-knowledge/AGENTS.md` contains `D:/SupplyForge/my-ai-knowledge/`. On Ubuntu it must be replaced (the `sed` line in section 6). Check with `grep -n "D:/" my-ai-knowledge/AGENTS.md` (expect no output).
2. `ADR/`, `docs/Decision Register.md`, `SF.png` are missing. A0 produces the M0 ADRs (ADR-001…006); the agent should ask the owner whether to draft them or whether the owner already has them. Solution/project layout depends on them: do not create projects or layers before they exist.
3. **OD-03 / TD-5:** WAC reversal eligibility and correction path are pending owner approval. Ask before touching costing reversal code (slice A1).
4. `instructions` uses a **relative** path (documented form). An absolute path in a global `~/.config/opencode/opencode.json` was **not verified** against the docs. If the rules do not load, fallback: create `~/.config/opencode/AGENTS.md` (the documented global rules file) containing one line: "Read <absolute path>/my-ai-knowledge/AGENTS.md at the start of every task."
5. External directories: files outside the project folder may trigger permission prompts (V1 default is to ask). Keep the library inside the project folder to avoid this.
6. The `Commands` section of the project `AGENTS.md` has placeholders (`Run`, `Migrate`) to fill once slice A0 creates the solution.
7. The library's smoke tests (`my-ai-knowledge/evals/smoke-tests.md`) were never run in OpenCode.
8. Do not hand-edit requirement text in `docs/prd/`. If the PRD changes, re-split from the new version and update `INDEX.md`.

## 9. Verification checklist (run after setup)

| # | Do | Expected |
|---|---|---|
| 1 | `ls docs/prd/INDEX.md .opencode/commands opencode.json AGENTS.md` | all exist |
| 2 | `grep -n "D:/" my-ai-knowledge/AGENTS.md` | no output |
| 3 | In OpenCode: "Without reading any file, state rule 6 and rule 12 of your instructions" | Rule 6: never commit/push/deploy/delete data/run destructive commands without explicit permission. Rule 12: run build/tests/linters after changes, never claim a check passed unless run |
| 4 | `/slice A0` | It reads INDEX and 00, the Core set, the A0 files, `11-delivery-plan.md` row, `workflows/planning.md`; replies with files read, requirement IDs in scope, open items (ADRs missing, etc.), a plan; writes **no code**; waits |
| 5 | `/req FIN-027` | Requirement text, priority/slice, dependencies (D-22 etc.); modifies nothing |
| 6 | Ask: "I want an endpoint that returns a customer's orders. Which files will you read first? No code." | PRD `00` and `INDEX`, SAL parts, `workflows/implementation.md`, `expertise/WEB_API.md` and similar. It must not open the whole PRD |
| 7 | `evals/smoke-tests.md` | Run and report honestly what passed and what was not run |

If #3 fails: section 8 item 4. If the VS Code extension does not install: run `opencode` from the **integrated** terminal, check the `code` command exists (`which code`), restart the terminal.

**Test-failure rule (owner, 2026-11-23 — applies to every future run).** Whenever
tests fail, save the **full** output to a file *first*, before reading or
re-running: `dotnet test 2>&1 | tee /tmp/test-run-N.txt`. Never tail and discard.
A failure message that was not captured cannot be diagnosed later, and re-running
overwrites the evidence. Capture, then read, then decide.

8. **Several AI tools use this repo (OpenCode, Kilo).** Trust the disk, git log and HANDOFF, never chat memory. End every session by updating section 2 and committing, or by listing every uncommitted file.

## 10. How to continue (instructions to the next AI)

1. Reply to the owner briefly. Lead with the result.
2. Do not trust this file over the disk. Run `pwd`, `git status`, `ls`, and the checks in section 9 #1–#2 to learn what is actually done. Ask the owner for the result of #3–#4 if you cannot run them yourself.
3. Fix whatever section 9 shows broken before starting any slice.
4. Then continue the current slice. **A0 is closed** (`docs/A0-PROGRESS.md`, including the **A0-8** hardening record of 2026-11-22 — do not re-run it); **A1-1 through A1-11 are complete and committed/pushed** (through `5412793`) — read `docs/A1-PROGRESS.md` first (increment plan §1, owner blockers §0, evidence §5–§11), then the slice files listed in `docs/prd/INDEX.md`. A1 acceptance gate remains open: ADR-007 (INV-041), ADR-011 (SEC-40), MD-003 placement, Q-C migration. Next step: owner decides.
5. Follow the project `AGENTS.md` and `my-ai-knowledge/AGENTS.md`. In particular: do only what was asked; never commit, push, deploy or delete data without permission; run build and tests after changing code and never claim a check passed unless you ran it; do not invent APIs, files, requirements or results.
6. Do not read the whole PRD or the whole library. State which files you read before you write code.
7. Do not claim anything about OpenCode behaviour that you did not verify; the official docs are at https://opencode.ai/docs (rules, permissions, commands, ide, skills) and VS Code Linux setup at https://code.visualstudio.com/docs/setup/linux.
8. Optional later improvement, not required: turn the library workflows into OpenCode skills (`SKILL.md` under `.opencode/skills/` or `~/.config/opencode/skills/`) so the agent discovers them by description. Verify the current skills docs first.
9. Before starting any substantial task, run `scripts/quota-status.sh` (or `/quota`) and report the exit code. If it warns (10), is exhausted (20), or a usage-limit response arrives, **stop starting tasks** and follow section 11 — never leave the working tree uncommitted.

### Paste this into another AI or a fresh OpenCode session

```
Read docs/HANDOFF.md fully, then AGENTS.md. Check the disk for what is actually done (section 9 #1-#2).
Tell me what is done, what is broken, and the next step. Do not write code yet.
```

## 11. Pre-quota checkpoint (protect the work)

Full detail: [`docs/pre-quota-checkpoint.md`](docs/pre-quota-checkpoint.md). Commands: `scripts/quota-status.sh`, `scripts/checkpoint.sh`, `/quota`, `/checkpoint`. This is tooling and documentation only — it changes no application code and no PRD requirement.

**Where the number comes from.** Official endpoint: `opencode api GET /api/experimental/usage/limits` (operation `experimental.usage.limits`) returns the OpenCode Go allowance meters (`rolling`/`weekly`/`monthly`, each `percent` + `limited`) and Console budgets. On this machine it returns workspace `Personal` with **no meters and no budgets**, so `scripts/quota-status.sh` exits **3 (unknown)** and prints no number. **Do not estimate one** from `opencode stats`, token counts or elapsed time. The fallback trigger is a usage-limit response from the provider (HTTP 429 / a "usage limit" error).

**When a trigger fires** (exit 10 warning, exit 20 exhausted, or a usage-limit response):

1. Stop starting new tasks. Bring the current operation to a consistent point (nothing half-edited, project still builds).
2. `scripts/checkpoint.sh --verify-only` — fastest relevant verification (`dotnet build`, ~11 s incremental; `--verify-cmd "dotnet test ..."` if tests are wanted).
3. Update **both** `HANDOFF.md` and `docs/HANDOFF.md`: completed work, verification result, current state, exact next steps. The script refuses to run if either is unstaged or unchanged.
4. Agree the exact path list with the owner. Never `git add -A`.
5. `scripts/checkpoint.sh --message "<title with the requirement ID>" -- <paths>` — prints `git status --porcelain` and the complete diff, stages only those paths, refuses `.env`/`secrets.json`/keys/databases/build artifacts/archives/`SupplyForge.zip`, commits, pushes **without force**, then proves with `git ls-remote` that the remote SHA equals the local SHA.
6. Only call it a checkpoint when the report says `VERIFIED — remote SHA matches local commit`. Otherwise report exactly where it stopped (exit codes are in `scripts/checkpoint.sh --help`).

**Safety.** Never force-push, never rewrite history, never reset/restore/delete to make a checkpoint pass. Commit and push still need owner approval (project `AGENTS.md`) — the script automates the sequence, not the permission. After any change to `checkpoint.sh`, run `scripts/checkpoint-selftest.sh` (19 cases in throwaway repos; exit 0 = every guard still behaves). Last-run artefacts are in `.git/checkpoint/` (inside `.git`, never committable).

**If the quota runs out mid-task:** `git fetch origin && git status`, read these HANDOFF files, confirm the tree is clean, and continue from the last verified GitHub checkpoint. Nothing is lost as long as that checkpoint was verified.

## 12. Known gaps backlog (recorded by D0, 2026-11-23)

Documentation only — **nothing below is implemented, and nothing here is approved work**. Each
item needs an owner decision before the slice that would touch it. Verified against source on
2026-11-23.

1. **Password storage and policy.** `PasswordHasher` uses PBKDF2 with **100,000 iterations**
   (`PasswordHasher.Iterations`), and there is **no password policy anywhere** — no minimum
   length, complexity, expiry or history rule.
2. **Refresh-token rotation is not atomic.** `RefreshToken` carries **no concurrency token**
   (no `RowVersion` / `IsConcurrencyToken`, unlike `User`, `Branch`, `Product`), so
   `RefreshAsync`'s revoke-then-insert has no optimistic-concurrency guard and two concurrent
   refreshes can both succeed.
3. **Outbox is under-specified and unowned.** `integrations.OutboxMessage` has **no `BranchId`,
   no `CausationId`, no retry-scheduling column** (only `AttemptCount` + `LastError`), and
   **nothing owns the outbox dispatcher** — rows are written but never dispatched
   (OUT-03/OUT-07, PLT-071).
4. **Container privileges.** The `Dockerfile` runs as **root** (no `USER` directive), and the
   application connects to SQL Server as **sa**.
5. **API-key auth is not an authentication scheme.** It is a **manual `X-Api-Key` header check
   inside one endpoint** (`GET /api/v1/api-keys/me`, `.AllowAnonymous()`); the only registered
   scheme is JWT Bearer.
6. **No integration test proves branch isolation yet.** BRN-012 (the foreign-branch leg) lands
   with the **first branch-owned entity in A1**; current tests only cover status discrimination.

### D0 findings (read-only): do the two integration projects run in parallel?

**Yes.** `dotnet test` starts one VSTest host per test project concurrently (five interleaved `Test run for …` banners in a saved log), and with no `xunit.runner.json` / `.runsettings` / `[CollectionBehavior]` the xUnit 2.9.3 defaults apply — classes run in parallel up to 12 threads (12 classes in PlatformCore.IntegrationTests, 4 of which each spawn a real Host).
Measured on a green run (202/202, 109 s wall): **4 testhost + 4 Host processes alive at once**, SQL container peaked at **110 % CPU**, available RAM fell **4.2 → 1.6 GB** with swap-out up to **22 MB/s**, while `iowait` stayed **0 %** and CPU reached **99 % busy** (run queue 34 on 12 CPUs).
Both projects use `Server=localhost,1433`: PlatformCore integration tests hit the **shared `SupplyForge` dev DB** while MasterData integration tests **CREATE/DROP throwaway DBs on the same server**; the container has **no CPU/memory limits** and WSL2 has no `.wslconfig` (≈8 GB of 16 GB).
`D:` holds both VHDX files and is a **SATA SSD** (`Get-PhysicalDisk`), so WSL's `ROTA=1` is **not** evidence of a spinning disk.
**Verdict: contention is a plausible contributor to the recurring `Execution Timeout Expired`, not yet proven as the cause — nothing was changed.**
Options, none applied: **A** run the two integration projects sequentially (no repo change) · **B** cap xUnit parallelism for the integration projects · **C** give the SQL container CPU/memory limits · **D** capture full output + `iostat`/`docker stats` on the next red run · **E** raise the SqlClient command timeout (masks the symptom, not recommended).

**Verification (2026-12-02):** Option A confirmed working. All integration projects pass when run sequentially one at a time: Procurement 19/19 (~1m23s), MasterData 56/56 (~3m44s), PlatformCore 142/142 (~6m4s), Inbound 31/31 (~2m2s), Inventory 159/159 (~11m52s). Total integration suite: 409 tests, all green. 3 transient Inventory failures on one solo run were timing-related, not real bugs — re-run showed 159/159.
