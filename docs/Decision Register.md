# SupplyForge — Decision Register

**Purpose:** Track PA/PC items, ADR acceptance status, owner decisions (OD-n), and open questions (Q-n) with their defaults. Authority: PRD `00-how-to-use.md` rules 1–3, 7; `13` §13.2.  
**Created:** 2026-11-16 (file was missing; referenced by PRD §12 and `01` §1.3).  
**Status key:** `Accepted` · `Proposed (pending PO)` · `Open-PO` · `Default in force` · `Resolved` · `Superseded` · `Blocked`

---

## 1. M0 / A0 ADRs (this delivery)

| ID | Topic | PRD says | File status | Acceptance |
|---|---|---|---|---|
| ADR-001 | Solution layout + leaf contract assemblies | **DONE** in NFR-043(3) | Accepted 2026-11-16 | **Accepted** |
| ADR-002 | Event versioning + consumer-owned DTOs | **DONE** in NFR-043(4) | Accepted 2026-11-16 | **Accepted** |
| ADR-003 | Ambient TXN, outbox atomicity, DbContext composition | **DONE** in NFR-043(5) | Accepted 2026-11-16 | **Accepted** |
| ADR-004 | Identity: KDF, tokens, lockout, scope freshness | **Not named in PRD**; topic inferred from unassigned “(ADR)” pointers (PLT-010, SEC-02, PLT-ROLE-5) | Accepted 2026-11-16 | **Accepted — topic = Identity** |
| ADR-005 | Document numbering / sequences | **DONE** in NFR-043(9) | Accepted 2026-11-16 | **Accepted** |
| ADR-006 | API surface (version/routes/paging/errors/concurrency/idempotency/auth HTTP) | **Decided** NFR-044/045 | Accepted 2026-11-16 | **Accepted — `X-Api-Key` frozen** |
| ADR-007 | Approval engine | Required A1 (`11`) | **Accepted** (2026-12-26 — Option B: per-document approval state machines, no self-approval, existing approval permission, hardcoded P1 thresholds; generic configurable policies and delegation PLT-033 deferred to P2) | In progress |
| ADR-008 | Notifications + email fake | Required A0 (`11`, PLT-050…052) | Accepted 2026-11-16 | **Accepted** |
| ADR-009 | API keys with scopes | Required A0 (`11`, INT-050) | Accepted 2026-11-16 | **Accepted — `X-Api-Key` frozen** |
| ADR-010 | (Not specified in PRD reads) | Unknown | — | — |
| ADR-011 | Logo scope narrow + SEC-50/INT-005 → P2 justification | Referenced `11` | **Proposed** (ADR/ADR-011.md drafted 2026-12-06) | A1/P2 |
| ADR-013 | Dispatch remains billable (dispatch-then-cancel) | Resolved Q-14 | **Accepted 2026-12-14** (ADR/ADR-013.md; owner FIN-020 plan D1) | **Accepted** |
| ADR-014 | Currency / USD scale 2 | **DONE** NFR-043(11) | **Accepted 2026-12-14** (ADR/ADR-014.md; owner FIN-020 plan D2; records in-force default) | **Accepted** |
| ADR-015 | PO cancel/revised → inbound | Referenced INB-004/005 | **Proposed** (ADR/ADR-015.md drafted 2026-12-06) | A2 |
| ADR-016 | PRC-055 invoiced counters activate B2 | Referenced `11` | **Proposed** (ADR/ADR-016.md drafted 2026-12-06) | A2/B2 |
| ADR-017…019 | Proposals only | `00` rule 1 | Not accepted decisions | Stop-and-ask |
| ADR-020 | (Proposed) GR reduces incoming — OD-07 | `05-03` INV-065 | Proposal only | Stop-and-ask |

**Note:** PRD marks 001–006 core as required before projects (`AGENTS.md`, HANDOFF). **PO accepted ADR-001…006, 008, 009 on 2026-11-16** (including recommendation defaults; ADR-004 topic = Identity; API key header = `X-Api-Key`). Solution/projects may be created.

---

## 2. Items awaiting owner approval (OD-n) — do not implement behaviour

| ID | Topic | Requirement | Stage |
|---|---|---|---|
| OD-02 | `PurchaseOrderClosed` partial-close event | PRC-054, INB-006, INV-064; ADR-017 | A2+ / stop-and-ask |
| OD-03 | WAC late-reversal eligibility | WAC-07; TD-5; ADR-018 | **Before A1 costing** |
| OD-04 | Line discount approval details | SAL-022 | A3+ |
| OD-05 | Credit override contract | SAL-061; MOD-12 note; ADR-019 | A3+ |
| OD-07 | GR decrements incoming same TXN | INV-065; ADR-020 | A2+ |

---

## 3. Open questions (Q-n) — defaults in force where stated

| ID | Status | Default / note | Decide by |
|---|---|---|---|
| Q-1 | Default in force; ADR-014 **Accepted 2026-12-14** | USD scale 2 (TD-1, ADR-014); locale Open-PO | Before B2 |
| Q-2 | Open-PO | Tax/legal config only; not P1-blocking | Before real deployment |
| Q-3 | Open-PO | Placeholder branch names OK until seed | Before demo seed |
| Q-4 | Resolved | Agreements & customer returns stay P2 | — |
| Q-5 | Default in force | TD-2 manual mark-sent / email optional (**ADR-008**) | Before B4 |
| Q-6 | Open-PO | Credit thresholds config; non-blocking for code | Before A3 demo |
| Q-7 | Resolved | Lots P2 | — |
| Q-8 | Open-PO | Audit retention duration; use configurable default | Before B4 |
| Q-9 | Default + Open-PO | Two-level approval seeds (ADR-007); threshold numbers later | Before demo seed |
| Q-10 | Default in force | API-first, no UI for gates (D-1) | Before B4 if UI wanted |
| Q-11 | Open (future) | Cross-branch relax; P1B uses TD-8 `finance.payment.cross_branch` | Non-blocking |
| Q-12 | Default in force | No WAC true-up (TD-4) | Before B2 |
| Q-13 | Default in force | No Adjustment→Returns in P1 (TD-7) | Before B3 |
| Q-14 | Resolved for P1; ADR-013 **Accepted 2026-12-14** | Dispatch stays billable (ADR-013; owner FIN-020 D1) | PO override until B1 start |

---

## 4. Temporary defaults (TD-n) relevant near-term

| ID | Default | Owner | Decide by |
|---|---|---|---|
| TD-1 | USD scale 2 | PO | Before B2 |
| TD-2 | Email optional; manual mark-sent OK | PO | Before B4 |
| TD-3 | Credit check fails closed | Architect | A3 design review |
| TD-5 | WAC scale 8; reversal pending OD-03 | Architect+PO | Before A1 costing |
| TD-6 | A5 money stub **SKIP** | PO | Start of B1 |
| TD-10 | Shipment TXN2 idempotent by DispatchId (ADR-003) | Architect | Test before A4 |
| TD-11 | `platform.audit.read` granted to Company Administrator only — agent default — owner review (PRD §2.6.1 states no bundle mapping for audit read; most restrictive option in force) | PO | AUDIT-READ-1 inc. 3 review |

---

## 5. PA / PC items

| ID | Item | Status |
|---|---|---|
| PA-17 | A5 money stub optional; default skip | In force (TD-6) |
| PA-18 | **DM-3 amendment, owner-accepted 2026-11-24:** Guid surrogate keys are the project key style (not BIGINT). Accepts option (a) of `A1-PROGRESS.md` §0 B4 — the default already in force since A1-1 (`Company.Id`, `Branch.Id`, all A0 platform ids). DM-3's BIGINT text stands superseded for surrogate keys; no conversion scheduled. | **Accepted** (A1-3 answer D2) |
| — | Other PA/PC | None recorded yet |

---

## 6. Missing inputs still blocking implementation

| Input | Impact |
|---|---|
| ~~PO acceptance of ADR-001…006, 008, 009~~ | **Done 2026-11-16** — M0 unblocked |
| ~~ADR-004 topic confirmation~~ | **Done — Identity** |
| ADR-007, 011, 015, 016 (ADR-013/014 Accepted 2026-12-14, FIN-020 D1/D2) | Later slices / money |
| Env: SQL Server 2022 via Compose approved; migrations on **local Docker DB only** allowed | M0-2 / M0-3 |
| ~~Baseline git commit~~ | **Resolved 2026-11-18** — commit/push allowed only per explicit owner approval (aligns with HANDOFF and AGENTS) |

---

## 7. Change log

| Date | Change |
|---|---|
| 2026-11-16 | Register created; ADR-001…006, 008, 009 drafted as Proposed pending PO review |
| 2026-11-16 | PO accepted ADR-001…006, 008, 009 + defaults; ADR-004 topic = Identity; `X-Api-Key` frozen; M0-0…M0-5 approved; local-only EF migrations approved; no baseline commit |
| 2026-11-24 | **PA-18 added:** owner accepted Guid surrogate keys as the project key style — DM-3 amendment (A1-3 answer D2). A1-3 design decisions D1–D17 and Q1–Q7 recorded in `docs/A1-PROGRESS.md` §1b |
| 2026-12-03 | **Stabilization pass (no new owner decision):** fixed PlatformCore.IntegrationTests CI failure (missing `InboundDbContext` DI), fixed 28 build warnings, implemented 5 missing cross-module providers, expanded migration test to 7 modules, repaired `test-all.sh`/`ci.yml`. Recorded in `docs/HANDOFF.md` §2a. No accepted decision changed; all blockers below remain open. |
| 2026-12-03 | **A2 supplier returns implemented (INB-039…042):** SupplierReturn entity + service + Inventory return command + migration `A2B11InboundSupplierReturns` (file-only) + 15 tests. Closes the last unblocked P1A A2 requirement. No owner decision required (INB-039…043 are P1A, no ADR/OD dependency). |
| 2026-12-03 | **INB-042 Finance consumption implemented:** `SupplierReturnPostedConsumer` → `SupplierReturnExpectationService` records one `SupplierReturnExpectation` per return (idempotent, audited, branch-safe, transactional); migration `B2B5FinanceSupplierReturnExpectation` (file-only); 11 tests. INB-042 now Complete. Credit-note auto-creation scope is a non-blocking owner brief (`docs/OWNER-DECISIONS-REVIEW.md` §6); manual FIN-007 is the implemented default. INB-043 remains deferred to B3. |
| 2026-12-03 | **FIN-041 credit exposure + atomic reserve/release implemented (MOD-11…15 base path):** `CustomerCreditExposure` + `CreditReservation` + `CreditExposureService` (atomic check-and-set, fail-closed, idempotency, Version token); `ICustomerQuery` contract + `CustomerQuery` provider; migration `B2B6FinanceCreditExposure` (file-only); 15 tests. Override path (SAL-061/OD-05/ADR-019) remains blocked and is not implemented. |
| 2026-12-04 | **FIN-030 AR customer payments — record/reverse core implemented (P1B):** `CustomerPayment` + `CustomerPaymentReversal` entities + `CustomerPaymentService` (FIN-030 record: amount/method/reference/customer validation, immutable FIN-046 `RecordingBranchId` = recorder branch, `finance.payment.record`, branch guard, IDEM-02/03/05 wait-and-replay idempotency, FIN-013 duplicate warning, transactional; FIN-014 reverse: never deletes, idempotent no-op, audited `CustomerPaymentReversal`); EF mappings + DI + migration `B2B7FinanceCustomerPayments` (file-only); 14 tests. **Allocation to a `CustomerInvoice` is NOT implemented** — FIN-020's `CustomerInvoice` entity does not exist (blocked, needs owner brief). Full suite 949/949. |
| 2026-12-05 | **IDEM-06 idempotency retention implemented (P1A):** `IdempotencyKey.ExpiresAt` (set at claim = now + retention; NULL = never reclaim); `TryClaimWithRetentionAsync` (default 72h; dispatch→invoice keys 7 days); `IIdempotencyCleanup.CleanupExpiredAsync` set-based reclaim (Completed + elapsed only; never InProgress; concurrent-safe; bounded); Host `IdempotencyCleanupWorker`; migration `A1_IdempotencyKeyExpiresAt` (file-only); 8 tests. Full suite 970/970. |
| 2026-12-05 | **A3 Sales foundation — draft Sales Order implemented (P1A, SAL-030/031/020/022/023/001/074):** new `Sales` module (Domain/Contracts/Infrastructure) with `SalesOrder`/`SalesOrderLine`/`SalesOrderStatus`, branch-scoped `SalesDbContext` (`sales` schema), `SalesOrderService.CreateDraftAsync` (customer via contract, branch guard, price snapshot from `Product.DefaultPrice`, tax-exclusive FIN-CALC-05/06/09 math, non-zero discount rejected OD-04, idempotent) + `SalesOrderQueryService`; MasterData.Contracts extended (`ProductDto.DefaultPrice`, `ITaxRateQuery`, `ICustomerQuery.GetCustomerAsync`) with real providers; migration `A3B1InitialSales` (file-only); 13 tests. **Confirm NOT implemented** — blocked on INV-021/D-14 (stock reservation) and SAL-061/OD-05/ADR-019 (credit override). Full suite 970/970. |
 | 2026-12-05 | **A3 Sales completion — draft retrieval, line management, availability (P1A, SAL-030/050/033/040):** `ISalesOrderQuery.GetSalesOrderDetailAsync` (full order + lines); `SalesOrderService.UpdateDraftLinesAsync` (Draft-only line replace + re-price, branch guard, idempotent, RowVersion backstop); `ISalesAvailabilityQuery`/`SalesAvailabilityQuery` re-exposes Inventory `IAvailabilityQueryService` as a read-only hint (never fabricates reserved). CI + `test-all.sh` include Sales (15 projects). D-14 brief prepared (`docs/D-14-RESERVATION-DECISION-BRIEF.md`) — **no reservation code** pending owner approval. Full suite 976/976. |
 | 2026-12-06 | **D-14 reservation DRAFT on disk — NOT a decision, NOT accepted:** a working draft (Inventory `Reservation`/`StockBalance.Reserved`/`Backorder` pending-demand ledger/`IReservationCommand`/`ReservationService` with 1205 retry/a **real FIFO `BackorderAllocator`** draining oldest demand on stock increase or release/migrations `D14Reservation`+`D14Backorder`/16 integration + 4 unit tests) exists to prove the Option 2+ design is implementable. **D-14 is still NOT Accepted**; INV-020…026 remain Missing/Blocked. The §14 five owner sign-off items are still required before this can be treated as final or committed. Open question recorded: Sales-side backorder system-of-record vs Inventory allocation queue. See `docs/OWNER-DECISIONS-REVIEW.md` and `docs/HANDOFF.md` §2. |
 | 2026-12-06 | **A4 analysis — no safe independent slice remains:** SHP-001 (Carrier) is the only D-14-independent A4 requirement and is already implemented; every other FUL/SHP requirement is blocked on D-14 approval, the missing Fulfillment module, OD-05/ADR-019, or missing ADRs 013–016. No code changed. |
 | 2026-12-06 | **A3 Sales Confirmation + credit reservation DRAFT on disk — NOT a decision, NOT accepted:** `SalesOrderService.ConfirmAsync`/`CancelAsync` implemented on the real ambient transaction (SAL-031/032/060/024/052-credit/PLT-073a): credit gate via `IReserveCredit` (MOD-12), `ConfirmedAt` immutable, order number on confirm, cancel releases via `IReleaseCredit` (MOD-14); `SalesOrder.ConfirmedAt` + migration `20261206173112_SalesConfirm` (file-only); `AmbientDbSessionFactory` made **reentrant** (nested `BeginAsync` joins the owner TXN) so the cross-module credit call is atomic. 11 Sales integration tests (incl. concurrent same-key confirm — exactly one credit reservation, and SEC-12 IDOR foreign-branch denial). **SAL-041 stock reservation (D-14), SAL-061 override (OD-05/ADR-019), and Sales-side backorder ownership remain blocked** — see `docs/SALES-CONFIRM-DECISION-BRIEF.md`. Full suite 1028/1028. |
 | 2026-12-06 | **IDEM-06 reliability + SEC-12 IDOR + OUT matrix (P1A, no owner decision):** `CleanupExpiredAsync` now retries the whole sweep on SQL 1205 (bounded 5, 10–50 ms) — root cause of `IDEM_06_ConcurrentReclaim` flakiness was two concurrent set-based deletes deadlocking with no handling; each sweep is its own implicit TXN so the loser's retry sees zero rows (each row deleted once). SEC-12 foreign-branch IDOR leg completed for Sales (first branch-owned resource). OUT-01…07 matrix corrected Partial→Complete (was stale "columns incomplete"). Full suite 1028/1028, no flaky tests. |
 | 2026-12-06 | **Decision-readiness package (documentation only, no code, no approval granted):** drafted ADR-011 (logo/P2), ADR-013 (dispatch billable), ADR-014 (USD scale 2), ADR-015 (PO→inbound), ADR-016 (invoiced counters) — all **Proposed**. ADR-007 (approval engine) reviewed, evidence current. Consolidated `docs/DECISION-ROADMAP.md` (independent vs chained decisions, Sales→reservation→Fulfillment→Dispatch→Shipping→Invoice chain, B3 = future P1B not owner-blocked). ADR-017…020 NOT drafted — tied to genuinely-open OD-02/03/05/07 (would invent decisions). |
| 2026-12-08 | **Owner decision: invoice generation uses `AwaitingInvoice` until FIN-020 exists** (FIN-027/037/039). `Succeeded` is reserved for generations with a linked `CustomerInvoiceId`. One file-only migration authorized (`20261208013930_B1InvoiceGenerationAwaitingInvoice`) to widen `CK_InvoiceGeneration_Status_Valid` (+`AwaitingInvoice`) and `CK_InvoiceGenerationAttempt_Status_Valid` (+`Processed`), plus an idempotent data fix converting false-Succeeded rows. Migration is file-only — NOT applied to any shared DB; throwaway test DBs only. `ProcessGenerationAsync` now sets `AwaitingInvoice` + attempt `Processed`; FIN-037 surfaces `AwaitingInvoice`; FIN-039 flags `Succeeded`+null `CustomerInvoiceId` and `AwaitingInvoice` (reason `awaiting_fin_020`) as mismatches. |
| 2026-12-08 | **D-14 reservation draft neutralized by feature flag default OFF — NOT approved, NOT accepted.** INV-020…026 remain Missing/Blocked. Draft code (Inventory `Reservation`/`StockBalance.Reserved`/`Backorder`/`IReservationCommand`/`ReservationService`/`BackorderAllocator`/migrations `D14Reservation`+`D14Backorder`) exists on disk but is inert: `Inventory:Reservation:Enabled` defaults to `false` (`src/Host/SupplyForge.Host/appsettings.json`); `ReservationService`/`IReservationCommand` are registered only when ON; when OFF, `IReservationCommand` resolves to `DisabledReservationCommand` throwing `ReservationDisabledException`; `StockMovementPoster` skips `BackorderAllocator.AllocateAsync` (no wide lock, no poster→allocator lock-ordering 1205 deadlock). D-14 acceptance requires: (a) sorted wide-lock acquisition BEFORE the single-row lock in `StockMovementPoster` (all 8 poster callers), (b) 1205 whole-transaction retry for every poster caller, (c) deterministic ON-mode deadlock repro test un-skipped and green. See `docs/D-14-RESERVATION-DECISION-BRIEF.md` §14.
| 2026-12-10 | **SAL-RESERVE-1: SAL-041/042/044 unblocked by D-14 acceptance; reservation flag flipped ON:** owner approved (a) SAL-041/042/044 implementation, (b) flipping `Inventory:Reservation:Enabled` to true after green verification with it ON (OFF remains supported — Sales Confirm/Cancel/CancelLine fail closed with a SAL-041/042/052 domain error when disabled, agent default; `IReservationCommand.IsEnabled` added to detect it), (c) one additive file-only Sales migration if SAL-044 persistence needed (used: `SalesLineChosenWarehouse` — nullable `SalesOrderLine.WarehouseId`; file-only, never applied to the dev DB). SAL-044 (agent default — owner review): customer-default leg unavailable (Customer has no default-warehouse field; no document warehouse exists) → best availability among the selling branch's active warehouses, ties by (Code, Id), all-zero → first active, none at all → confirm domain-error rollback. SAL-042: wait-backorder + cancel-line implemented (new per-line `ReleaseLineAsync`); ship-partial deferred (needs Fulfillment SAL-051, not approved); quantity-reduction endpoint deferred (no pre-existing API; SAL-050 Draft edits precede reservation). Finance MOD-12 concurrent-first-reserve unique-violation (2627/2601) in-TXN retry fix included — exposed by `SAL_041_ConcurrentConfirms_NeverOverReserve`. PART 0: Inventory Integration 187/187, 0 skipped (no `[Fact(Skip)]`); §12.2/§12.9 strict legs written (+2 tests). Verified OFF and ON: build 0 errors, format 0, Architecture 22/22, migrations-from-scratch 1/1, `test-all.sh` 1109/1109 both modes; Sales Integration 34/34 ×3 ON, Inventory Integration 189/189 ×3 ON; leaks 0→0. NOT approved/done: Fulfillment/picking/dispatch (SAL-051, INV-024 pick), SAL-061 credit override (OD-05/ADR-019), cross-branch reservation, ADR-007, B-12, package changes, merge to main. |
| 2026-12-10 | **D14-ACCEPT-1 implemented and verified — design approved, enablement NOT approved:** owner approved brief §13 items 1–5 (Option 2+ sorted UPDLOCK wide locks + whole-TXN 1205 retry; FIFO by `SalesOrder.ConfirmedAt` immutable + tie-breaks; partial+backorder; Reserved-cache invariant; same-branch default/cross-branch rejected). Hardening: poster wide sorted lock before single-row lock gated on pending backorders (flag ON), allocator ORDER BY, consume fail-closed guard, shared `DeadlockRetry` (ambient-first attempt, fresh-scope replay only on genuine 1205, branch-scope propagated) at all poster-caller TXN owners (Inventory Reserve/Release/Consume, Adjustment, OpeningImport, Transfer ship/receive; Inbound GoodsReceipt/SupplierReturn/Putaway). 7 new deterministic tests (brief §12.2/5/6/8/9/12; §12.15 pick deferred — Fulfillment empty, SAL-041 wiring unapproved). Verified: build/format 0, Architecture 22/22, migrations-from-scratch 1/1, test-all 1092/1092, Inventory Integration 187/187 ×3, leaks 0→0. No migration created/applied; `Inventory:Reservation:Enabled` remains OFF — flipping the default remains an owner decision. INV-027 P2 deferred unchanged. |
| 2026-12-10 | **FULFILL-1 owner approvals (A4 Fulfillment P1):** (a) create Fulfillment module `src/Modules/Fulfillment` (own DbContext/schema, MOD rules, arch tests); (b) ONE initial file-only Fulfillment migration + at most ONE additive file-only migration in another module if strictly needed — never applied to the dev DB; (c) implement PRD pick/pack/dispatch P1 scope (FUL-001…003, 010…014, 020…022 data, 030…035, 040; SAL-051; INV-024/026) that does NOT depend on OD-05/ADR-019, ADR-007, or B-12; checkpointed increments, commits approved. NOT approved: package changes, merge to main, carrier/external integrations beyond existing contracts, HTTP endpoints beyond PRD P1. |
| 2026-12-11 | **FULFILL-1 complete (A4 Fulfillment P1 built):** module created (PART 0 Finance 2627 insert-or-get audit `4aeebe4`; INC1 skeleton+migration `c02e2f6`; INC2 create/claim `08b64d0`; INC3 INV-024 pick transition — Inventory migration `20261211013139_ReservationPickTransition` used the one other-module slot, file-only `744b932`; INC4 pack + dispatch TXN1 (`ShipmentDispatched` outbox) + SAL-051 guard + Sales status advance `4b51ab1`; INC5 HTTP surface + `FulfillmentSeed` `9bdf344`). Verified: build 0 errors, format 0, Architecture 22/22, scratch 1/1, `test-all.sh` exit 0 1165/1165 (18 projects), leaks 0→0; no migration applied to the dev DB. Agent defaults (owner review): fulfillment permissions Company-Administrator-only (TD-11 pattern); `Idempotency-Key` header required on POSTs; re-create returns existing order; staging = first active unblocked by (Code, Id); carrier optional. Deferred (not approved/built): SHP-010 shipment row (migration budget exhausted — outbox handoff only), FUL-036…038 (P1B), SAL-061 (OD-05/ADR-019), ADR-007 dependents (FUL-004), B-12 dependents, FUL-015/041, print rendering, merge to main. Evidence: `docs/A4-PROGRESS.md`. |
| 2026-12-11 | **SHIP-1 PART 0 housekeeping (no owner decision):** HANDOFF §2 rotated 117 → 38 lines (closed-slice bullets B1-CLOSEOUT-2…FULFILL-1 moved verbatim to `docs/HANDOFF-ARCHIVE.md` §"SHIP-1 PART 0 rotation (2026-12-11)"; §2 now lists the 5 approval-tracked file-only pending migrations). Read-only dev-DB history check found only schemas integrations/inventory/master_data/platform (partial) on that DB — ~25 migration files are unapplied there including earlier Finance/Inbound/Procurement/Sales/Inventory ones; the 5 tracked in §2 are the approval-tracked file-only set, full enumeration in `docs/SHIP-1-PROGRESS.md`. Throwaway-DB flake root-caused: `CREATE DATABASE`/`BACKUP` ran at the default 30s SqlCommand timeout under parallel load (FULFILL-1 PLT_052 timeout); fixed test-infra only (120s timeout + retry ×3 on SqlException in all 9 `ThrowawayDatabase.cs` copies + `ExecOnMasterAsync`); proof: `test-all.sh` exit 0 twice in a row (1165/1165), leaks 0→0. Commit `5879cd6`. |
| 2026-12-11 | **SHIP-1 owner approvals (P1 Shipping):** (a) implement P1 Shipping — SHP-010 shipment record + SHP-011…032 as the PRD marks P1 — consuming Fulfillment's `ShipmentDispatched` outbox event (idempotent consumer, MOD rules, contracts only); (b) up to TWO additive file-only migrations (Shipping, plus one other module only if strictly needed), never applied to the dev DB; (c) HTTP endpoints the PRD requires for P1 shipping, existing permission/policy pattern, role grants most restrictive (TD-11 pattern) recorded as agent default. NOT approved: anything depending on OD-05/ADR-019, ADR-007 or B-12 (skip + record); real carrier/external API calls (existing Integrations contracts only; stub/adapter boundary if needed); package changes; merge to main; applying migrations. |
| 2026-12-11 | **SHIP-1 complete (A4 Shipping P1A built):** PART 0 HANDOFF rotation + throwaway-DB hardening `5879cd6`; Register+plan `96d82ef`; INC1 shipment record from `ShipmentDispatched` — idempotent consumer, `Shipment.DispatchId` UNIQUE, file-only migration `20261211112326_A4B2ShipmentsTracking` (one of two approved slots used; second unused) `67d85db`; INC2 lifecycle/tracking/delivery (SHP-011/013/014/020/021/022/023-sweep/030/031/032, Sales `(Shipped, Delivered)` advance) `4b99fd3`; INC3 HTTP surface (15 endpoints `/api/v1/shipping`, `shipping.shipment.read/manage` + `shipping.carrier.manage`, CompanyAdministrator-only seed, auth matrix +15 rows) `ba08599`; INC4 SHP-023 notify leg (`ShipmentExceptionNotificationConsumer` → broadcast notification, no migration) `a46f7ab`. Verified: build 0 errors, format 0, Architecture 22/22, scratch 1/1, `test-all.sh` exit 0 1231/1231 (18 projects; baseline 1165), leaks 0; no migration applied to the dev DB (full read-only enumeration of 30 pending dev-DB migrations in `docs/SHIP-1-PROGRESS.md`). Agent defaults (owner review): permissions Company-Administrator-only (TD-11); `Idempotency-Key` mandatory on POSTs except the overdue sweep; Delivered only via confirm-delivery with proof; forward-rank-only tracking advance; SHP-023 window 7 days, sweep via endpoint (no P1 worker), crash-redelivery may duplicate the broadcast; shipping cost >2dp rejected, never changes stock value; cancel only before pickup. Deferred: P2 SHP-002/003/012/024/033 + automated carrier adapters/webhooks, P3 SHP-034, OD-05/ADR-019 + ADR-007 + B-12 dependents, FIN-020 brief, merge to main. SHP-001 Complete in P1 manual form (no credential fields exist; encryption leg applies with P2 adapters). Evidence: `docs/SHIP-1-PROGRESS.md`. |
| 2026-12-10 | **Owner decision (CLEANUP-BATCH-1 / proposal Q6): INV-081 has no implementation** — verified no stock-valuation code exists in Inventory (the traceability row previously claimed Complete). INV-081 is recorded **Missing — deferred to B3 (RPT-020 stock level/value read model)**; no standalone Inventory valuation query will be built. Same batch: AUDIT-READ-1 committed (`dc97869`, `08fb802`); traceability rows PLT-041/045/022 corrected to Complete, PLT-043/PLT-076 to Partial (rows PLT-045/PLT-076 were absent and are added); INV-011 completed with the periodic `StockReconciliationWorker`; NFR-042/NFR-061 completed via CI format + container-build steps. |
| 2026-12-14 | **FIN-020 plan D1–D11 approved (INC1 authorized):** owner approved `docs/FIN-020-PLAN.md` decisions D1–D11. **ADR-013 Accepted** (D1), **ADR-014 Accepted** (D2). D5: optional `Customer.PaymentTermId` (separate MasterData file-only migration approved for its increment) with **30-day due-date fallback** when unset (supersedes the plan's DueDays=0 recommendation). D8 condition: final partial invoice absorbs rounding remainder so Σ invoices = SO total exactly; test required in INC3. D4 condition: pre-enrichment events without prices stay `AwaitingInvoice` and must not fail the consumer; test required in INC2. No scope beyond INC1 approved by this entry. |
| 2026-12-15 | **FIN-025 AR credit notes: Option A on all 5 decisions (`docs/OWNER-BRIEF-2.md`), INC1 authorized (schema+domain, file-only migration, no HTTP):** credit note reduces open balance; invoice status label unchanged by a credit note **except amendment:** if payments + credit notes cover the invoice total (open balance 0), status becomes `Paid` — balance 0 must never show `PartiallyPaid` (this is a forward transition, compatible with FIN-022 forward-only; the brief's Option B concern materializes only on void-after-Paid, an INC2 sub-decision); applying to an unpaid balance decrements exposure outstanding-invoices; credit notes on `Paid` invoices allowed as customer credit (status stays `Paid`, exposure not decremented again, cumulative cap = original total per FIN-CALC-13); credit note exceeding open balance rejected whole (nothing persisted, INC4 pattern). INC2/INC3 not authorized by this entry. |
| 2026-12-15 | **B-12: Option B approved** — Finance/Inbound HTTP doors open administrators-only first (proven Fulfillment/Shipping TD-11 pattern), widen role list later by separate decision. No HTTP work in this step. |
| 2026-12-15 | **FIN-025 INC2 authorized (owner full-authority message, service layer only, no HTTP):** `CustomerCreditNoteService` create/apply/void mirroring AP `CreditNoteService` + `CustomerPaymentService.AllocateAsync` (permissions `finance.creditnote.create/apply/void` constants already exist — reused for AR, no new codes/catalogue rows; branch derived from the invoice). **Void-after-Paid sub-decision (agent choice under owner instruction to pick the safest): voiding an Applied note is BLOCKED when it would reopen a Paid invoice** (invoice `Paid` and open balance after void > 0). Rationale: FIN-022 forward-only statuses + the 2026-12-15 amendment flip to Paid must not be silently reversed; a corrected note can be issued instead. Void remains allowed on Draft notes and on Applied notes whose void leaves balance 0 or invoice unpaid (exposure restored in the same TXN). |
| 2026-12-16 | **Dev-DB migration apply authorized (owner message 2026-12-16; lifts file-only rule for dev DB `SupplyForge` only):** agent decision under the readiness doc's two open confirmations — apply **ALL** pending migrations per DbContext in documented dependency order (platform → master_data → integrations → inventory → procurement → inbound → fulfillment → sales → shipping → finance), including untracked integrations/procurement/inbound chains and inventory A2B3+D14×2, since `AllMigrationsApplyFromScratchTests` proves clean scratch application. Safeguards: verified compressed+CHECKSUM backup copied to `~/backups/` BEFORE any apply; idempotent scripts generated to /tmp and reviewed (no DROP of existing objects); stop on first error, no fix-forward; no DROP/TRUNCATE/DELETE; rollback = backup restore (never EF Down on dev). |
| 2026-12-16 | **FIN-014 traceability clarification:** PRD FIN-014 ("never delete payment; reversal entry") is **AP-side** (supplier payments, alongside FIN-011/FIN-012). AR customer-payment reversal attaches to **FIN-030** (AR record/allocate/reverse requirement); the same never-delete/reversal rule is mirrored for AR without reusing the AP ID. AR test names/comments re-tagged FIN_014→FIN_030 (2026-12-16 CI-gap commit); AP FIN_011/FIN_012/FIN_014 tagging unchanged. |
| 2026-12-15 | **FIN-HTTP authorized (owner full-authority message; B-12 Option B): Finance AR HTTP layer `/api/v1/finance`, CompanyAdministrator-only, no widening.** Agent decisions recorded: (a) NEW read codes `finance.customerinvoice.read` + `finance.customercreditnote.read` (PermissionCodes) — unavoidable, none existed; payment/credit-note command codes reused (`finance.payment.record/allocate/cross_branch`, `finance.creditnote.create/apply/void`); all seeded idempotently CompanyAdministrator-only by Host `FinanceArSeed` (catalogue rows for command codes were previously unseeded). (b) `Idempotency-Key` mandatory on POSTs (Shipping default); missing → 400. (c) Reverse-payment `reversedBy` = authenticated caller identity. (d) Read filters: invoices `customerId/status/branchId`, credit notes `customerInvoiceId/customerId/status`; foreign-branch single-read → 404 (BRN-012). (e) No new migrations; HTTP tests in PlatformCore.IntegrationTests (real-Host pattern) with Finance migrations applied to the throwaway clone only. Plan: `docs/FIN-HTTP-PLAN.md`. |

---

## 8. A1-4 owner decisions (2026-11-24)

### Accepted

| ID | Decision |
|---|---|
| Q-A | `Warehouse.Code` unique company-wide, **non-filtered**. |
| Q-B | Entity/table name **`StorageLocation`** (DM-9.2). |
| Q-C | `IsCompanyWide` on `platform.User` in **Part 2**, migration **file only**. BRN-010: "Users assigned one+ branches or company-wide scope flag." |
| Q-D | `ICurrentBranchScope` = `BranchIds` + `IsCompanyWide` + `CanAccess(Guid)`. |
| D1 | **One** branch-scoping mechanism; every future stock table carries `WarehouseId` directly. |
| D2 | MasterData owns `ILocationDeactivationGuard` in `MasterData.Contracts`; Inventory implements it in **A1-5**; A1-4 ships a public placeholder that allows everything. |
| D3 | `CreatedAt`/`UpdatedAt` are `datetimeoffset`, set from `TimeProvider`, **no SQL default**. |
| D4 | **No delete operation**; `Restrict` only blocks deleting a parent with children; cross-module references are plain `Guid` with **no FK** (DM-4). |
| D5 | `Warehouse.Code` unique company-wide, non-filtered. |
| D6 | Branch scope must **not** use `AmbientDbSession`; `ICurrentBranchScope` on the Platform Core side; EF global filter reads a **DbContext property**; out-of-scope create rejected; company-wide sees all; a user with no branches sees nothing. **Part 2 only.** |
| — | **Removed** `CK_StorageLocation_IsBlocked_Implies_Inactive`: not PRD-required; a blocked Storage location can stay active. |
| D7 | NFR-023 pagination (2026-12-22, autopilot): offset paging `page`/`pageSize` 1-based, default page size 20, server-side max 100; `page<1` or `pageSize<1` or `pageSize>100` rejected with 400 `validation_failed` ProblemDetails; deterministic ORDER BY with unique `Id` tie-breaker; envelope `PagedResult<T>` (same shape as `AuditLogPageResult`, PLT-076/INV-013). Pre-existing audit endpoint keeps its PLT-076 clamp (unchanged). Source: ADR-006 §3 + approved recommendation (default 20/max 100) + owner instruction 2026-12-22; repo convention PLT-076/INV-013. |
| D8 | Step 3 Requisition approval Q-9 fail-closed (2026-12-27, owner directive): no owner-approved approval threshold exists (Q-9 open), so `RequisitionCommandService` does NOT auto-approve on Submit — a submitted requisition always requires an explicit Approve/Reject/ReturnForChange decision. No placeholder threshold (no 1000/5000/0) is used. Reuses the ADR-007 Option B single permission `perm:approval.approve` (PLT-034), branch/company scope, no self-approval (PLT-032, via new `CreatedByUserId`/`ApprovedByUserId`), rowversion concurrency + idempotency, and atomic audit + `ApprovalDecided` outbox. Configure real thresholds later only via an owner decision + ADR-019 (deferred P2). |

### Open

| ID | Requirement |
|---|---|
| Q-E | Null branch scope must **fail closed for normal requests**; **seed and migration operations must retain the required system-level data access**. **Accepted** (2026-12-26 — Option A: fail-closed implemented via NoBranchScope + BranchGuard; SystemBranchScope seed/migration/background only, never HTTP). |

## 9. Workflow authority

- Owner decisions recorded here override agent assumptions and old plans.
- A superseded plan must be marked `SUPERSEDED` with a link to its replacement.
- No commit, push, or migration application without separate explicit owner approval.
- If HANDOFF, Git, actual source, or this register disagree, stop and report; never resolve with assumptions.
- If the previous agent's inactivity cannot be verified, do not write until the owner confirms the handoff.
