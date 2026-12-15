# SupplyForge — Owner Decision Review (pre-A3 gate)

**Purpose:** Give the product owner a single, exhaustive, prioritized agenda of every
decision that still blocks work, ranked by business impact and dependency order. It does
**not** implement A3, does **not** decide anything for the owner, and does **not** modify
the PRD. Every "recommended" line is a recommendation for the owner to accept or reject —
not an approval.

**Written:** 2026-12-03 · **Branch:** `fix/plt-032-failclosed` @ `1c4656d` (4 ahead of `main`) · 37 uncommitted files (prior work preserved, not to be committed without approval).
**Sources read:** `docs/HANDOFF.md`, `docs/Decision Register.md`, all PRD requirement parts
(`05-01`…`05-12`, `06a`–`06d`, `07`–`13`, `02b`, `appendix-c`), and the INB-039…043
implementation (`SupplierReturn.cs`, `SupplierReturnService.cs`, `SupplierReturnCommand.cs`,
unit + integration tests).

> **2026-12-06 update — decision-readiness package:** ADR-011/013/014/015/016 are now
> **drafted (Proposed)**; ADR-007 (approval engine) reviewed with current evidence. The
> consolidated `docs/DECISION-ROADMAP.md` ranks independent vs chained decisions and the
> Sales→reservation→Fulfillment→Dispatch→Shipping→Invoice chain. **B3 Reporting is P1B,
> fully specified, and NOT owner-blocked** (future milestone after B1/B2 data). No status
> below changed to Complete/Accepted — drafting an ADR is not acceptance.

---

## 0. Verified baseline (evidence)

- Build: **0 errors / 0 warnings**. Format: clean (`--verify-no-changes` exit 0).
- Tests: **1028/1028** (472 unit + 22 architecture + 534 integration) across 17 projects, run sequentially
  (`scripts/test-all.sh`). All 8 module migrations apply from scratch (NFR-050). No flaky tests — the
  previously flaky `IDEM_06_ConcurrentReclaim` SQL 1205 deadlock was root-caused and fixed (bounded retry).
- **INB-039…043 Supplier Return** re-verified against exact PRD acceptance criteria
  (INB-043 is **not** in this range's Complete set — see below):
  - INB-039 (separate doc, never auto-created from inspection): **Complete** — `SupplierReturnService`
    is a standalone service; `SupplierReturn` domain comment cites INB-037; no inspection code path creates it.
  - INB-040 (lines/reason/qty; statuses Draft→Approved→Shipped→Confirmed by Supplier→Closed/Cancelled):
    **Complete** — `SupplierReturnStatus` + `SupplierReturnService` transitions; 11 unit + 4 integration tests.
  - INB-041 (ship posts SupplierReturn movement from Quarantine/agreed location): **Complete** —
    `SupplierReturnCommand` posts an `Issue` movement (negative qty) through `StockMovementPoster`.
    **Movement-type justification (verified):** the PRD `StockMovement.MovementTypes` enum has no
    `SupplierReturn` type; WAC-04 and WAC-06 explicitly define "supplier return ship" as an **Issue**
    at current WAC. `Issue` + negative qty is therefore the PRD-correct movement, not a shortcut.
    The poster (`StockMovementPoster.PostAsync`) is the single authority for `BranchId` (resolved from
    warehouse, line 50) and branch access (line 48), so the command not setting `movement.BranchId`
    is **not** a defect. Evidence: `SupplierReturnCommand.cs:44` (`MovementTypes.Issue`, `Qty = -returnQty`);
    `StockMovementPoster.cs:137` (`Issue => isOutbound`); unit test
    `INB_041_ShipReturn_PostsMovement_AndPublishesEvent` asserts the posted movement fields.
  - INB-042 (notify Finance to expect a credit/debit note): **Complete** — the
    `SupplierReturnPosted` outbox event **is published** on ship
    (`SupplierReturnService.cs:228`) **and consumed** by the new
    `SupplierReturnPostedConsumer` → `SupplierReturnExpectationService`, which
    records exactly one `SupplierReturnExpectation` per supplier return
    (idempotent, audited, branch-safe, transactional). Verified by 5 unit + 4
    real-SQL-Server integration tests + 2 consumer-contract tests (including a
    duplicate-delivery no-op and a branch-isolation rejection). **Scope note (not
    a gap):** INB-042 requires Finance to be <i>notified to expect</i> a note; it
    does <b>not</b> authorise auto-creating a `CreditNote` (no amount / note
    number / invoice linkage exists in the event). The actual credit/debit note
    remains a manual FIN-007 action — see the owner brief in §6.
  - **INB-043 (rejection rates feed supplier reporting): Missing — deferred to Reporting (B3).**
    No Reporting module/read model exists; `grep -rniE "INB-043|rejection rate" src tests` returns
    nothing. The INB-039…043 range is **never** marked Complete as a whole.
  - Cross-cutting on the return path: branch derived from source receipt (BRN/DM-1), idempotency
    IDEM-01…05, ambient transaction MOD-TXN-01, audit on every transition, negative-qty outbound
    (INV-040) — all present.
- Known limitation (documented, not a defect): Inbound/Finance have **no HTTP endpoints** (service
  layer only; B-12 deferred). `gh` CLI not installed → PR/Actions status unverifiable.

---

## 1. How to read this document

Each decision below has: **affected requirement IDs · business problem · options · pros/cons ·
dependencies & consequences · recommendation · what stays blocked until decided.** Decisions are
ordered by a combined score of (business impact × how many downstream requirements depend on it).

Status legend (from `docs/Decision Register.md`): **Open-PO** = owner answer required ·
**Proposed** = ADR drafted, acceptance pending · **Not drafted** = mechanism not yet written ·
**Default in force** = conservative default applies until overridden · **Resolved** = settled.

---

## 2. Prioritized decision agenda (ranked)

| # | Decision | Type | Blocks | Business impact |
|---|---|---|---|---|
| 1 | **ADR-015** PO cancel/revise → inbound | Not drafted | INB-004, INB-005 (+A2 correctness) | High — data integrity of expected deliveries |
| 2 | **ADR-007** Approval engine acceptance | Proposed | INV-041, FIN-006, PLT-030…034, A1 gate | High — gates A1 acceptance & all approvals |
| 3 | **ADR-014** Currency / USD scale 2 | Not drafted | FIN-CALC-01…04, all money code | High — blocks any money work (B2 already coded on TD-1) |
| 4 | **B-12** Inbound/Finance HTTP endpoints | Open | INB/FIN reachability over HTTP | High — modules exist but unreachable via API |
| 5 | **OD-05 / ADR-019** Credit override contract | Proposed | SAL-061, MOD-12 note, A3 | High — A3 credit-check design |
| 6 | **OD-04** Line-discount approval detail | Open | SAL-022, A3 | Medium — A3 pricing |
| 7 | **Q-C** `IsCompanyWide` scope semantics | **Accepted** (Decision Register §8, 2026-11-24) | BRN-010, all branch scoping | Medium — cross-branch visibility |
| 8 | **Q-E** Null branch scope fail-closed | Open | BRN-001…014, seeding/migration | Medium — security + seed ops |
| 9 | **ADR-013** Dispatch remains billable | Not drafted | FIN-029a, SAL-052, B1 | Medium — B1 already coded on it |
| 10 | **ADR-016** PRC-055 invoiced counters @ B2 | Not drafted | PRC-055 | Medium — B2 counters |
| 11 | **OD-02 / ADR-017** `PurchaseOrderClosed` partial-close | Proposed | PRC-054, INB-006, INV-064 | Medium — A2 close path |
| 12 | **OD-07 / ADR-020** GR decrements incoming same TXN | Proposal | INV-065 | Medium — A2 projection |
| 13 | **ADR-011** Logo scope + SEC-50/INT-005 → P2 | Not drafted | SEC-40, A0 gate item | Low-Med — A0/A1 gate |
| 14 | **Q-2** Tax/legal jurisdiction | Open-PO | FIN-CALC config only | Low — not P1-blocking |
| 15 | **Q-3** Branch names/codes seed | Open-PO | Demo seed | Low — placeholders OK |
| 16 | **Q-6** Credit/overdue thresholds | Open-PO | A3 demo seed | Low — config, non-blocking code |
| 17 | **Q-8** Audit retention duration | Open-PO | SEC-31, B4 | Low — default applies |
| 18 | **Q-9** Approval threshold numbers | Default+Open-PO | Demo seed | Low — two-level seeds default |
| 19 | **Q-5** Email in P1 vs manual | Default+Open-PO | B4 | Low — TD-2 default |
| 20 | **Q-11** Cross-branch relax (future) | Open (future) | FIN-050b | None now — explicitly non-blocking |
| 21 | **Q-12** WAC true-up on credit variance | Default+Open-PO | WAC-06, B2 | Low — TD-4 default |
| 22 | **Q-13** Adjustment→Returns in P1 | Default+Open-PO | INV-091, B3 | Low — TD-7 default |
| 23 | **Q-1** Locale confirmation | Default+Open-PO | Money scale | Low — USD default |
| 24 | **Q-10** Thin demo UI | Default+Open-PO | B4 | Low — API-first default |

> Items 1–8 should be decided **before A3 starts**. Items 9–13 before their named slice.
> Items 14–24 are non-blocking defaults; listed for completeness and traceability (NFR-051).

---

## 2a. Blocking classification (replaces the earlier blanket "1–8 before any A3")

Not every item 1–8 blocks *all* A3 work. Classified by actual reach:

**A. Blocks all A3 development (must decide before any A3 code):**
- **OD-05 / ADR-019** (credit override contract) — A3's core is the credit-check/reserve orchestration;
  without the override contract the reserve/release design cannot be finalized.
- **Q-E** (null-scope fail-closed) — every Sales query/write is branch-scoped; null-scope
  fail-closed semantics must be settled before any Sales endpoint is written.
  (Q-C is **Accepted** per Decision Register §8 — `IsCompanyWide` on `platform.User`, Part 2 —
  so it no longer gates; only its Part-2 column implementation remains.)

**B. Blocks specific Sales requirements (A3 can start on other requirements):**
- **OD-04** (line-discount approval, SAL-022) — blocks only SAL-022; other SAL requirements proceed.
- **ADR-007** (approval engine) — blocks INV-041 and INB-001's approval path and FIN-006; A3 Sales
  requirements that do not gate on approval (e.g. availability, SO draft) can proceed.

**C. Blocks only HTTP/API exposure (service layer can proceed):**
- **B-12** (Inbound/Finance HTTP endpoints) — blocks reaching Inbound/Finance over HTTP, not the
  underlying services or A3 Sales service logic.

**D. Can safely remain defaults temporarily (no A3 block):**
- **ADR-015** (INB-004/005) — A2 inbound correctness; does not block A3 Sales.
- **ADR-014** (currency) — already coded on TD-1 USD-2; blocks new money features, not A3 Sales.
- **ADR-013 / ADR-016 / OD-02 / ADR-017 / OD-07 / ADR-020 / ADR-011** — slice-specific (B1/B2/A2/A0),
  not A3 Sales.
- All Q-1…Q-13 defaults (items 14–24) — non-blocking by PRD §13.1.

> Net: only **OD-05/ADR-019 and Q-E** truly gate the start of A3 (Q-C is Accepted). The rest gate named
> requirements, HTTP exposure, or later slices.

---

## 3. Per-decision detail

### 1. ADR-015 — PO cancel/revise → inbound (blocks INB-004, INB-005)
- **Problem:** When a PO is cancelled or revised, the open expected delivery must react, but the
  exact mechanism (event vs command, how "remaining expected qty" is recomputed, how received qty
  floors a revision) is unspecified.
- **Options:** (a) Inbound subscribes to `PurchaseOrderCancelled`/`PurchaseOrderRevised` events via
  outbox and updates its own expected-delivery rows; (b) Procurement calls an Inbound command in the
  same TXN; (c) hybrid (event for cancel, command for revise).
- **Pros/cons:** (a) keeps modules decoupled (MOD-4) but adds eventual-consistency lag; (b) is
  atomic but couples Procurement→Inbound at write time; (c) balances but is two mechanisms.
- **Dependencies/consequences:** INB-005 requires "revision must not reduce ordered qty below
  received qty" — the chosen mechanism must read received counters (already available via
  `IAcceptedQtyQuery`/goods-receipt data). Wrong choice risks silent over/under-expectation.
- **Recommendation:** Option (a) event-driven via outbox, consistent with D-3 hybrid and MOD-4;
  INB-006/OD-02 (item 11) should reuse the same subscription.
- **Stays blocked:** expected-delivery correctness on PO cancel/revise until decided.

### 2. ADR-007 — Approval engine (blocks INV-041, FIN-006, PLT-030…034, INB-001; A1 gate)
- **Problem:** Approval engine is implemented as "Option B" but the ADR is only **Proposed**; the
  A1 acceptance gate and every approval-gated transition depend on formal acceptance. **INB-001**
  (approved PO creates expected delivery) depends on the PO-approval path, so it is affected if the
  approval acceptance changes the approve transition.
- **Options:** (a) accept ADR-007 as drafted; (b) revise then accept; (c) reject and redesign.
- **Pros/cons:** (a) unblocks immediately, code already matches; (b) safer if owner wants changes;
  (c) costly rework.
- **Dependencies/consequences:** A1 gate open; INV-041 cannot be called "done"; INB-001 expected-delivery
  creation on PO approval; FIN-006; Q-9 threshold numbers (item 18) plug into this engine.
- **Recommendation:** Accept as drafted (Option a) — implementation already verified green.
- **Stays blocked:** A1 acceptance sign-off, INV-041 "done", FIN-006, INB-001 approval path.

### 3. ADR-014 — Currency / USD scale 2 (blocks FIN-CALC-01…04, money code)
- **Problem:** Currency ADR file is **missing**, yet B2 money code is already written on default
  TD-1 (USD scale 2). The mechanism (single base currency, decimal scale, rounding) needs an
  accepted ADR before further money work.
- **Options:** (a) draft+accept ADR-014 codifying TD-1/USD-2; (b) change base currency/scale.
- **Pros/cons:** (a) matches shipped code, zero rework; (b) forces money rework across B2.
- **Dependencies/consequences:** FIN-CALC-01…04, FIN-CALC-09 rounding, Q-1 locale (item 23).
- **Recommendation:** Draft+accept ADR-014 = USD scale 2 (Option a).
- **Stays blocked:** any new money feature (B2 extension, B3 financial reports) until accepted.

### 4. B-12 — Inbound/Finance HTTP endpoints (blocks INB/FIN API reachability)
- **Problem:** Inbound and Finance modules are service-layer only; the Host boots but these modules
  are unreachable over HTTP. A permission-matrix/endpoint owner decision is deferred.
- **Options:** (a) expose endpoints now with a defined permission matrix; (b) keep service-only
  through A3 and expose at B1/B2 gate; (c) expose read-only first.
- **Pros/cons:** (a) makes modules usable/demoable now but needs the full permission matrix
  (PLT-020) settled; (b) defers work but leaves modules untestable end-to-end; (c) partial.
- **Dependencies/consequences:** BRN-011…014 404/403 tests, SEC-10…13, NFR-002.
- **Recommendation:** Option (a) with the permission matrix as part of the decision; at minimum
  expose the supplier-return + goods-receipt paths needed for A2/A3 demos.
- **Stays blocked:** end-to-end HTTP/permission testing of Inbound/Finance.

### 5. OD-05 / ADR-019 — Credit override contract (blocks SAL-061, MOD-12 note, A3)
- **Problem:** How a caller overrides a failed credit check (permission, reason, audit, exposure
  adjustment) is a **proposed** ADR (019), not accepted. A3 credit-check orchestration depends on it.
- **Options:** (a) accept ADR-019 as proposed; (b) fail-closed with no override in P1 (TD-3 default);
  (c) override only with `finance.credit.override` + reason + audit.
- **Pros/cons:** (a) enables sales on hold-release; (b) safest but blocks legitimate orders;
  (c) balanced, matches MOD-12/15.
- **Dependencies/consequences:** SAL-061, MOD-12…15 reserve/release, FIN-041 exposure, TD-3.
- **Recommendation:** Option (c) — accept ADR-019 with explicit permission + reason + audit.
- **Stays blocked:** A3 credit orchestration design and SAL-061.

### 6. OD-04 — Line-discount approval detail (blocks SAL-022, A3)
- **Problem:** Whether/how line discounts above a threshold require approval is unspecified.
- **Options:** (a) line discount always allowed, approval only on order total; (b) per-line threshold
  approval; (c) no discount approval in P1.
- **Pros/cons:** (a) simplest, matches FIN-CALC-07 "line-level only in P1"; (b) more control, more
  config; (c) least flexible.
- **Dependencies/consequences:** SAL-022, approval engine (item 2), FIN-CALC-06/07.
- **Recommendation:** Option (a) — line-level discount in P1, approval on order total.
- **Stays blocked:** A3 discount/approval behavior.

### 7. Q-C — `IsCompanyWide` scope semantics (blocks BRN-010 scoping)
- **Problem:** `IsCompanyWide` on `platform.User` was accepted (Part 2, migration file only) but the
  runtime semantics (does company-wide bypass branch filters for reads AND writes? audit?) need confirmation.
- **Options:** (a) company-wide sees all branches, still audited; (b) company-wide sees all but writes
  require explicit branch selection; (c) company-wide = superuser.
- **Pros/cons:** (a) matches D6/BRN-006; (b) safer for writes; (c) risky.
- **Dependencies/consequences:** BRN-001…014, Q-E (item 8), all branch-filtered queries.
- **Recommendation:** Option (a) for reads + (b) for writes (company-wide must pick a recording branch,
  esp. for payments FIN-046).
- **Stays blocked:** final branch-scope filter semantics.

### 8. Q-E — Null branch scope fail-closed (blocks BRN-001…014 + seeding)
- **Problem:** A user with no branch scope must fail closed for normal requests, but seed/migration
  operations need system-level data access. No resolution chosen.
- **Options:** (a) system/internal context bypasses scope only for seeding/migration; (b) seed uses a
  dedicated system user with company-wide; (c) fail closed everywhere, seed via raw SQL.
- **Pros/cons:** (a) clean separation; (b) reuses existing model; (c) brittle.
- **Dependencies/consequences:** BRN-012 404, SEC-10, seeding (Q-3).
- **Recommendation:** Option (a) — explicit system context for seed/migration only.
- **Stays blocked:** seed/migration data access + null-scope behavior tests.

### 9. ADR-013 — Dispatch remains billable (blocks FIN-029a, SAL-052; B1)
- **Problem:** If a dispatch commits and the SO is later cancelled before invoice generation, the PRD
  resolves "invoice anyway" (Q-14) but the ADR is **not drafted**; B1 is already coded on this rule.
- **Recommendation:** Draft+accept ADR-013 codifying Q-14 (dispatch billable, correction via credit note).
- **Stays blocked:** formal B1 billing-policy sign-off (code already matches default).

### 10. ADR-016 — PRC-055 invoiced counters activate B2 (blocks PRC-055)
- **Problem:** PRC-055 invoiced-counter activation is tied to B2; ADR not drafted.
- **Recommendation:** Draft+accept ADR-016 activating PRC-055 at B2.
- **Stays blocked:** PRC-055 counter behavior sign-off.

### 11. OD-02 / ADR-017 — `PurchaseOrderClosed` partial-close (blocks PRC-054, INB-006, INV-064)
- **Problem:** Mechanism for closing remaining expected qty after partial receipt is **proposed** (017).
- **Recommendation:** Accept ADR-017; reuse the ADR-015 subscription (item 1).
- **Stays blocked:** PO partial-close + expected-delivery close.

### 12. OD-07 / ADR-020 — GR decrements incoming same TXN (blocks INV-065)
- **Problem:** Whether goods receipt decrements the incoming projection in the same transaction is a
  **proposal** (020).
- **Recommendation:** Accept ADR-020 (same-TXN decrement) — matches INB-025 "one TXN".
- **Stays blocked:** incoming-projection consistency on GR.

### 13. ADR-011 — Logo scope + SEC-50/INT-005 → P2 (blocks SEC-40; A0/A1 gate)
- **Problem:** Logo-upload scope and the P2 justification for webhooks need an ADR; SEC-40 is P1A.
- **Recommendation:** Draft+accept ADR-011 (narrow logo scope; SEC-50/INT-005 stay P2).
- **Stays blocked:** SEC-40 sign-off.

### 14–24. Non-blocking defaults (recorded for traceability)
- **Q-2** tax/legal: config only, no compliance claimed — decide before real deployment.
- **Q-3** branch names/codes: placeholders acceptable until demo seed.
- **Q-6** credit/overdue thresholds: config; seed before A3 demo.
- **Q-8** audit retention: configurable default until set (B4).
- **Q-9** approval thresholds: two-level seeds default (ADR-007); numbers before demo seed.
- **Q-5** email: TD-2 manual mark-sent default; confirm before B4.
- **Q-11** cross-branch relax: future only; current P1B requires `finance.payment.cross_branch` (TD-8).
- **Q-12** WAC true-up: TD-4 no true-up default; before B2.
- **Q-13** Adjustment→Returns: TD-7 strict guard default; before B3.
- **Q-1** locale: USD scale 2 default (ADR-014/TD-1); confirm before B2.
- **Q-10** thin UI: API-first default (D-1); before B4 if UI wanted.

---

## 4. Requirement traceability matrix (one row per individual PRD requirement ID)

Status key: **Complete** = production impl + meaningful test(s) verified · **Partial** = some
behavior implemented, a named piece missing · **Missing** = no production impl · **Deferred** =
out of current slice (P2/P3 or later slice) by PRD. "Blocker" = owner decision required.

### Platform Core (PLT) — A0
| ID | Status | Evidence | Tests | Blocker |
|---|---|---|---|---|
| PLT-001 | Complete | PlatformCore auth/JWT | PlatformCore unit+integration | — |
| PLT-002 | Complete | Refresh rotation/reuse/revoke | PlatformCore tests | — |
| PLT-003 | Complete | Rate limiting/lockout | PlatformCore tests | — |
| PLT-010 | Complete | Identity (ADR-004) | PlatformCore tests | — |
| PLT-011 | Complete | Refresh token lifecycle | PlatformCore tests | — |
| PLT-020 | Complete | Permission catalogue | PlatformCore tests | — |
| PLT-021 | Complete | Roles bundle permissions | PlatformCore tests | — |
| PLT-022 | Complete | User/role/branch scope; every protected endpoint declares an explicit perm:* policy or AllowAnonymous (incl. AuditReadPolicy on GET /api/v1/audit) | EndpointAuthorizationCoverageTests, HttpAuthMatrixTests (401/403 per endpoint) | Q-C, Q-E |
| PLT-023 | Complete | Branch scope filter | PlatformCore tests | Q-C |
| PLT-024 | Complete | Warehouse scope | PlatformCore tests | — |
| PLT-030 | Complete | ApprovalPolicy/Step | PlatformCore tests | ADR-007 |
| PLT-031 | Complete | ApprovalRequest/Decision | PlatformCore tests | ADR-007 |
| PLT-032 | Complete | No self-approval (fail-closed) | PlatformCore tests | — |
| PLT-033 | Complete | Approval by amount | PlatformCore tests | ADR-007 |
| PLT-034 | Complete | Approval audit | PlatformCore tests | ADR-007 |
| PLT-040 | Complete | AuditLog immutable | PlatformCore tests | — |
| PLT-041 | Complete | AuditLog searchable: `IAuditQuery`/`AuditQueryService` (PlatformCore) + `GET /api/v1/audit` — filters actor, entity type/id, action, correlation id, branch, date range (AUDIT-READ-1) | PLT_041_Search_*, PLT_041_Filter_*, PLT_041_Http_AuditSearch_* (AuditQueryTests, AuditEndpointsHttpTests) | — |
| PLT-043 | Partial | `AuditChangeMap` helper builds changed-field {old,new} maps / created values / status+reason (PLT-044-redacted); adoption at existing audit writer call sites is incremental (many callers still pass free-form/null details) | PLT_043_ChangedFields_*, PLT_043_CreatedValues_*, PLT_043_StatusChange_* (AuditChangeMapTests) | — |
| PLT-044 | Complete | Log redaction | PlatformCore tests | — |
| PLT-045 | Complete | Audit query API respects BRN scope: branch-scoped caller sees only own branches (null-branch rows excluded), caller-supplied foreign branch → 404 (BRN-012), no scope fails closed, company-wide/system unrestricted; HTTP via platform.audit.read policy; service in `AuditQueryService`, endpoint `GET /api/v1/audit` (AUDIT-READ-1) | PLT_045_Search_*, PLT_045_CallerSuppliedForeignBranch_ThrowsNotFound, PLT_045_NoBranchScope_FailsClosed, PLT_045_Http_AuditSearch_* (AuditQueryTests, AuditEndpointsHttpTests) | — |
| PLT-050 | Complete | Notification | PlatformCore tests | — |
| PLT-051 | Complete | Notification read | PlatformCore tests | — |
| PLT-052 | Complete | Notification job | PlatformCore tests | — |
| PLT-071 | Complete | `OutboxMessage` carries BranchId/CausationId/CorrelationId/Version/OccurredAt/AttemptCount/NextAttemptAt/ClaimedAt/ClaimId (migrations `AddOutboxDispatcherColumns`,`AddOutboxClaimId`); `OutboxDispatcher` retry+backoff+dead-letter+`RetryDeadLetterAsync`; dead-letter read + manual-retry endpoints (OUT-01…07) | PlatformCore tests | — |
| PLT-073a | Complete | DocumentSequence pattern | PlatformCore tests | — |
| PLT-073b | Complete | Unique constraint + generation | PlatformCore tests | — |
| PLT-073c | Complete | Gaps allowed | PlatformCore tests | — |
| PLT-073d | Complete | Voided not reused | PlatformCore tests | — |
| PLT-073e | Deferred | Fiscal rollover (P2) | — | — |
| PLT-076 | Partial | Paged lists with caps + total count: audit search (PLT-041) and inventory stock-movement history (INV-013) only; remaining list services/endpoints are unpaged and no shared paging type exists | PLT_076_Paging_*, PLT_076_Search_*, PLT_076_Http_AuditSearch_PagingAndTotalCount | — |
| PLT-ROLE-1 | Complete | Permission catalogue | PlatformCore tests | — |
| PLT-ROLE-2 | Complete | Separation of duties | PlatformCore tests | — |
| PLT-ROLE-3 | Complete | Branch/warehouse scope | PlatformCore tests | Q-C |
| PLT-ROLE-4 | Complete | Company-wide perms separate | PlatformCore tests | Q-C |
| PLT-ROLE-5 | Complete | Scope change delay/refresh | PlatformCore tests | — |
| PLT-ROLE-6 | Deferred | 2FA (P2) | — | — |

### Master Data (MD) — A1
| ID | Status | Evidence | Tests | Blocker |
|---|---|---|---|---|
| MD-001 | Complete | Company singleton | MasterData tests | — |
| MD-002 | Complete | Branch seed (3) | MasterData tests | Q-3 |
| MD-003 | Complete | Employee | MasterData tests | — |
| MD-004 | Complete | Product | MasterData tests | — |
| MD-005 | Complete | ProductCategory | MasterData tests | — |
| MD-006 | Complete | UnitOfMeasure + conversion | MasterData tests | — |
| MD-007 | Complete | Supplier + contacts/addresses | MasterData tests | — |
| MD-008 | Complete | Customer + contacts/addresses | MasterData tests | — |
| MD-009 | Complete | Warehouse | MasterData tests | — |
| MD-010 | Complete | StorageLocation | MasterData tests | — |
| MD-011 | Complete | TaxRate | MasterData tests | — |
| MD-012 | Complete | PaymentTerm | MasterData tests | — |
| MD-013 | Complete | ReasonCode | MasterData tests | — |
| MD-060 | Deferred | Import (P2) | — | — |
| MD-061 | Deferred | Duplicate detection (P2) | — | — |

### Inventory (INV/WAC) — A1
| ID | Status | Evidence | Tests | Blocker |
|---|---|---|---|---|
| INV-001 | Complete | StockBalance | Inventory tests | — |
| INV-002 | Complete | Availability buckets | Inventory tests | — |
| INV-004 | Complete | Non-negative/no double-reserve (available ≥ 0) | Inventory tests; Sales `SAL_041_ConcurrentConfirms_NeverOverReserve` (Reserved ≤ OnHand under concurrent confirms) | — |
| INV-010 | Complete | StockMovement ledger | Inventory tests | — |
| INV-011 | Complete | Movements immutable; read-only reconciliation service (`StockReconciliationService`) + periodic `StockReconciliationWorker` in Host (hourly default, system scope, log-only) | INV_011_* (StockReconciliationTests), INV_011_Worker_* (StockReconciliationWorkerTests) | — |
| INV-012 | Complete | Returns guarded (INV-091) | Inventory tests | — |
| INV-020 | Complete | Per-SO-line reservation (qty/warehouse/location/lot from available); outbound TransferOut/Issue refuse reserved stock (defect #3) | ReservationIntegrationTests (25 tests, ON-mode deterministically gated); `INV_020_Integration_TransferOutRefusesReservedStock`, `INV_020_Integration_IssueRefusesReservedStock` | — (D-14 ACCEPT-1; flag ON by default since SAL-RESERVE-1) |
| INV-021 | Complete | Atomic concurrent reservation: sorted UPDLOCK wide locks + whole-TXN 1205 retry (ambient-first, fresh-scope replay); forced real-1205 test | ReservationIntegrationTests (25 tests, ON-mode deterministically gated); `D14_Integration_ForcedDeadlock1205_RetrySucceedsOnce`, `D14_Integration_ReceiptVsReserveRace_NoOverReserve`; Sales `SAL_041_ConcurrentConfirms_NeverOverReserve` | — (D-14 ACCEPT-1; Sales legs SAL-RESERVE-1) |
| INV-022 | Complete | Serve in SO-confirmation order (FIFO by `SalesOrder.ConfirmedAt` immutable + tie-breaks) | ReservationIntegrationTests (25 tests, ON-mode deterministically gated) (§12.1 older-backorder + `D14_Integration_ConcurrentReceiptsWithBackorder_NoDeadlockFifo`) | — (D-14 ACCEPT-1) |
| INV-023 | Complete | Partial reservation; remainder → Inventory pending-demand `Backorder` ledger (Sales-side backorder ownership still open, see D-14 note below) | ReservationIntegrationTests (25 tests, ON-mode deterministically gated) (partial ×2 pre-existing); Sales `SAL_042_PartialReservation_BackordersRemainder_StillConfirms` | — (D-14 ACCEPT-1; Sales leg SAL-RESERVE-1) |
| INV-024 | Complete | Reservation states (Unpicked/PartiallyPicked/Picked/PartiallyConsumed/Consumed/Released/Expired) + **pick transition implemented in FULFILL-1 INC3**: pick moves Storage→Staging reserved (on-hand leaves at dispatch, INV-026), short-pick remainder → FIFO backorder, picked-return Staging→Storage; §12.15 closed | ReservationIntegrationTests (§12.15 split leg, concurrent-pick bound, short/return/release legs); Fulfillment `FUL_012/013/040` | — (FULFILL-1) |
| INV-025 | Complete | Release on cancel/reduce + same-TXN re-allocation to oldest pending demand | ReservationIntegrationTests (25 tests, ON-mode deterministically gated) (§12.14 pre-existing) | — (D-14 ACCEPT-1) |
| INV-026 | Complete | Consume picked-reserved on dispatch (Inventory path, fail-closed guard on Reserved/OnHand drift — defect #4); end-to-end dispatch wiring via Fulfillment `ConsumePickedAsync` inside dispatch TXN1 (FULFILL-1 INC4) | ReservationIntegrationTests (§12.7 consume legs + picked-consume legs); Fulfillment `FUL_031_Dispatch_*` | — (D-14 ACCEPT-1; SAL-041 wiring SAL-RESERVE-1; dispatch wiring FULFILL-1) |
| INV-027 | Missing (P2) | Expiry; multi-warehouse split lines — **P2 per PRD** (verified `05-03:43`) | — | D-14 (deferred) |

> **D-14 status (2026-12-05):** strategy validated → **CONDITIONAL GO** = Option 2+
> (`UPDLOCK,ROWLOCK,HOLDLOCK` on the balance key range, identical to `StockMovementPoster`,
> sorted lock order, bounded **1205 whole-transaction retry**, deterministic FIFO by
> `SalesOrder.ConfirmedAt` set once at confirmation + immutable (Drafts never queue), `Reservation`
> ledger + `StockBalance.Reserved` cache with reconciliation, BackorderAllocator on every
> stock-increasing/releasing path). Full brief + owner checklist:
> `docs/D-14-RESERVATION-DECISION-BRIEF.md`. **No reservation code** until owner sign-off;
> same-branch default, cross-branch gated. **INV-027 is P2 (deferred) — not a business decision.**
>
> **D-14 draft on disk (2026-12-06) — STILL NOT APPROVED:** a working draft now exists in
> Inventory (`Reservation`/`ReservationStatus`, `StockBalance.Reserved`, `Backorder`/
> `BackorderStatus` persistent pending-demand ledger, `IReservationCommand`/`ReservationService`
> Reserve/Release/Consume with 1205 whole-TXN retry, a **real FIFO `BackorderAllocator`** that
> drains the oldest pending demand on any stock increase or release, reconciliation, outbound
> refusal, migrations `D14Reservation`+`D14Backorder` file-only, 16 integration + 4 unit tests). It
> proves the design is implementable but **does NOT satisfy D-14** — INV-020…026 stay
> **Missing/Blocked** above until the owner signs off the §14 five items and D-14 is Accepted in the
> Decision Register. The draft must not be committed or presented as a completion claim.
>
> **D-14 implementation acceptance D14-ACCEPT-1 (2026-12-10) — design approved, enablement NOT
> approved:** owner signed §13 items (1)–(5) of the brief (Option 2+ sorted wide locks + whole-TXN
> 1205 retry; FIFO by `SalesOrder.ConfirmedAt`; partial+backorder; Reserved-cache invariant;
> same-branch default). Hardening implemented + verified: poster wide-lock-before-single-row gated
> on pending backorders, shared ambient-first/fresh-scope-replay 1205 retry at every poster-caller
> TXN owner (Inventory + Inbound), fail-closed consume guard, 7 new deterministic tests covering
> brief §12.2/5/6/8/9/12 (§12.15 pick deferred — Fulfillment empty). Evidence: build/format 0,
> Architecture 22/22, migrations-from-scratch 1/1, test-all 1092/1092, Inventory Integration
> 187/187 ×3, leaks 0→0 (brief §16). `Inventory:Reservation:Enabled` **remains OFF by default** —
> flipping it is a separate owner decision. INV-020/021/022/023/025/026 → Complete, INV-024 →
> Partial above; INV-027 stays Missing (P2).
>
> **SAL-RESERVE-1 update (2026-12-10):** owner unblocked SAL-041/042/044 (D-14 acceptance) and
> approved flipping `Inventory:Reservation:Enabled` to true after green ON verification (done;
> OFF remains supported — Sales fails closed SAL-041 when OFF, agent default). SAL-044 agent-default
> rule: customer-default leg unavailable (no such field) → best availability in selling branch,
> ties (Code, Id); chosen warehouse persisted per line (one additive file-only Sales migration).
> SAL-042 ship-partial deferred to Fulfillment. See `docs/A3-PROGRESS.md` + Decision Register
> 2026-12-10 SAL-RESERVE-1 row.
>
> **Precise unresolved question (recorded, not invented):** the PRD (INV-023) says the remainder is a
> "backorder to Sales". This draft stores Inventory's *stock-allocation* pending-demand ledger
> (`Backorder`) so FIFO (INV-022) can be honored on stock increases without a cross-module read; the
> *Sales-side* backorder (customer order management) is a downstream concern. Whether Sales must be
> the system of record (requiring a Sales query contract for Inventory to drain) is the open
> question — it does not block the reservation foundation.
>
> **FULFILL-1 update (2026-12-11):** owner approved the Fulfillment module + one initial
> file-only migration (+ one additive other-module slot, used by Inventory pick transition)
> + PRD P1 pick/pack/dispatch scope. Built: pick-task creation from active reservations,
> claim, INV-024 pick Storage→Staging (on-hand leaves at dispatch), short-pick backorder,
> pack, dispatch TXN1 (consume + Sales status advance SAL-031 + `ShipmentDispatched`
> outbox), SAL-051 cancel guard, HTTP surface with CompanyAdmin-only permission seed
> (agent default). INV-024 → Complete above; SAL-051 legs in the SAL row; FUL row Partial
> (P1B/P2 remainder deferred); SHP-010 shipment row deferred (migration budget —
> outbox-only handoff). Verified: test-all 1165/1165 exit 0, leaks 0. Evidence:
> `docs/A4-PROGRESS.md` + Decision Register 2026-12-10/11 FULFILL-1 rows.
>
> **SHIP-1 update (2026-12-11):** owner approved P1 Shipping (SHP-010 + P1A
> SHP-011…032) consuming `ShipmentDispatched`, up to two additive file-only
> migrations (one used: `20261211112326_A4B2ShipmentsTracking`, never applied to
> the dev DB). Built INC1–INC4: shipment row + idempotent consumer,
> lifecycle/tracking/delivery, HTTP surface (15 endpoints, CompanyAdmin-only
> seed), SHP-023 notify consumer. SHP P1A → Complete; P2/P3 deferred. Verified:
> test-all 1231/1231 exit 0, leaks 0. Evidence: `docs/SHIP-1-PROGRESS.md`.
| INV-030 | Complete | Adjustment | Inventory tests | — |
| INV-040 | Complete | Movement reason/comment/lines/status | Inventory tests | — |
| INV-041 | Partial | Approval-gated adjustment | Inventory tests | ADR-007 |
| INV-060 | Complete | Reorder point (rule-based) | Inventory tests | — |
| INV-063 | Complete | IncomingProjection | Inventory tests | OD-07/ADR-020 |
| INV-064 | Partial | PO-close projection | Inventory tests | OD-02/ADR-017 |
| INV-065 | Partial | GR decrements incoming same TXN | Inventory tests | OD-07/ADR-020 |
| INV-070 | Deferred | Lot/serial (P2) | — | — |
| INV-080 | Complete | WAC every issue records cost | Inventory tests | — |
| INV-081 | Missing | No valuation code exists in Inventory (verified 2026-12-10: no stock-value query; `AvailabilityResultDto` carries quantities only) — deferred to B3 (RPT-020 read model) by owner decision 2026-12-10 | — | B3 (Q2 publisher events) |
| INV-082 | Deferred | FIFO (P3) | — | — |
| INV-090 | Complete | Returns location, no customer-return workflow | Inventory tests | — |
| INV-091 | Complete | Reject Returns inbound w/o source+reason | Inventory tests | Q-13 |
| INV-100 | Complete | Availability query all buckets | Inventory tests | — |
| INV-NEG | Complete | No negative stock | Inventory tests | — |
| WAC-01 | Complete | Costing scope product+warehouse | Inventory tests | — |
| WAC-02 | Complete | Opening balances | Inventory tests | — |
| WAC-03 | Complete | Receipts formula | Inventory tests | — |
| WAC-04 | Complete | Issues at current WAC (incl. supplier return) | Inventory tests | — |
| WAC-05 | Complete | Transfers | Inventory tests | — |
| WAC-06 | Complete | Supplier return at WAC, no silent variance | Inventory tests | Q-12 |
| WAC-07 | Partial | Reversal preserves cost; late-reversal eligibility | Inventory tests | OD-03/TD-5 |
| WAC-08 | Complete | Zero-stock WAC | Inventory tests | — |
| WAC-09 | Complete | Scale 8 intermediates | Inventory tests | — |
| WAC-10 | Complete | Rounding/dust | Inventory tests | — |
| WAC-11 | Partial | ADR defines pool/membership/reversal/concurrency | — | OD-03 |

### Procurement (PRC) — A2
| ID | Status | Evidence | Tests | Blocker |
|---|---|---|---|---|
| PRC-001 | Complete | PurchaseRequisition | Procurement tests | — |
| PRC-002 | Complete | Requisition approval | Procurement tests | ADR-007 |
| PRC-003 | Partial | RFQ/quote/award | Procurement tests | ADR-007 |
| PRC-010 | Complete | PurchaseOrder + lines | Procurement tests | — |
| PRC-011 | Complete | PO revision | Procurement tests | ADR-015 |
| PRC-012 | Complete | PO cancel | Procurement tests | ADR-015 |
| PRC-020 | Complete | Direct PO threshold | Procurement tests | — |
| PRC-054 | Partial | PO partial-close event | — | OD-02/ADR-017 |
| PRC-055 | Partial | Invoiced counters @ B2 | — | ADR-016 |
| PRC-060 | Deferred | Reporting-only (B3) | — | — |

### Inbound (INB) — A2
| ID | Status | Evidence | Tests | Blocker |
|---|---|---|---|---|
| INB-001 | Complete | Approved PO → expected delivery | Inbound tests | ADR-007 (approval path) |
| INB-002 | Complete | Past-expected flag/notify | Inbound tests | — |
| INB-003 | Deferred | ASN (P2) | — | — |
| INB-004 | Partial | PO-cancelled → cancel expected delivery | Inbound tests | ADR-015 |
| INB-005 | Partial | PO-revised → update expected delivery | Inbound tests | ADR-015 |
| INB-006 | Missing | PO-closed partial-close consumer | — | OD-02/ADR-017 |
| INB-010 | Complete | Register delivery | Inbound tests | — |
| INB-011 | Complete | Unmatched cannot receive | Inbound tests | — |
| INB-020 | Complete | GR per PO line | Inbound tests | — |
| INB-021 | Complete | GR statuses | Inbound tests | — |
| INB-022 | Complete | Partial receipts | Inbound tests | — |
| INB-023 | Complete | Over-receive blocked | Inbound tests | — |
| INB-024 | Complete | Receipt destinations | Inbound tests | — |
| INB-025 | Complete | GR commit one TXN + event | Inbound tests | — |
| INB-026 | Complete | Completed GR immutable | Inbound tests | — |
| INB-030 | Complete | Inspection required flag | Inbound tests | — |
| INB-031 | Deferred | Inspection plans (P2) | — | — |
| INB-032 | Complete | Partial/multi-session inspection | Inbound tests | — |
| INB-033 | Complete | Accepted→Storage, Rejected→Quarantine | Inbound tests | — |
| INB-034 | Complete | InspectionCompleted IsFinal payload | Inbound tests | — |
| INB-035 | Complete | Inspection qty invariants | Inbound tests | — |
| INB-036 | Complete | Session ≤ Pending, no re-inspect | Inbound tests | — |
| INB-037 | Complete | Rejection ≠ return | Inbound tests | — |
| INB-038 | Complete | GR Under Inspection/Completed | Inbound tests | — |
| INB-039 | Complete | Supplier return separate doc | Inbound tests | — |
| INB-040 | Complete | Supplier return lines/statuses | Inbound tests | — |
| INB-041 | Complete | Ship posts Issue movement (WAC-04/06) | Inbound tests | — |
| INB-042 | Complete | Outbox published + `SupplierReturnPostedConsumer` → `SupplierReturnExpectationService` (one expectation per return) | Inbound tests + Finance 5 unit/4 integration + 2 contract | — (see §6 brief) |
| INB-043 | Missing | Rejection rates → supplier reporting | — | B3 Reporting |
| INB-050 | Complete | Discrepancies | Inbound tests | — |
| INB-051 | Complete | Close PO shortage reason+audit | Inbound tests | — |
| INB-060 | Complete | Putaway | Inbound tests | — |

### Sales (SAL) — A3 (foundation + confirm credit path in progress)
| ID | Status | Evidence | Tests | Blocker |
|---|---|---|---|---|
| SAL-001…074 | Partial | Sales module + draft SO create/retrieve/edit + availability hint (SAL-030/031/020/022/023/001/074/050/033/040); Confirm/Cancel with credit reservation (SAL-031/032/060/024/052-credit/PLT-073a) on the real ambient TXN (`ConfirmedAt` immutable, order number on confirm, `IReserveCredit`/`IReleaseCredit`, reentrant ambient session, migration `20261206173112_SalesConfirm` file-only); **SAL-041 stock reservation on confirm (same TXN as credit, MOD-12), SAL-042 partial→backorder + cancel-line, SAL-044 warehouse selection (agent-default rule; chosen warehouse persisted on `SalesOrderLine.WarehouseId`, migration `20261210215332_SalesLineChosenWarehouse` file-only) implemented in SAL-RESERVE-1 with `Inventory:Reservation:Enabled` ON by default**; **SAL-051: Sales cancel/cancel-line fail closed once picking started, status advance on pick/dispatch (InFulfillment/PartiallyShipped/Shipped) implemented in FULFILL-1**; credit override (SAL-061) and invoice allocation still missing | Sales unit 12 + integration 34; Fulfillment `SAL_051_SalesCancel_*` | OD-05/ADR-019 (SAL-061), Q-E, OD-04 (SAL-022) |

### Fulfillment (FUL) — A4 (P1 pick/pack/dispatch built in FULFILL-1; remainder deferred)
| ID | Status | Evidence | Tests | Blocker |
|---|---|---|---|---|
| FUL-001…040 | Partial | Fulfillment module built (FULFILL-1 INC1–5): create-from-reservations per warehouse (FUL-001), status machine (FUL-002), claim/release (FUL-011), pick list in path order (FUL-010), scan-verified pick + short-pick backorder with reason (FUL-012/013), staging resolution (FUL-014), packages with data (FUL-020/021/022-data), dispatch TXN1 with `ShipmentDispatched` outbox + consume (FUL-030/031/032/034-data/035), partial dispatch (FUL-033), cancel returns picked + releases (FUL-040); HTTP surface `/api/v1/fulfillment` (10 routes) + `fulfillment.read/pick.execute/dispatch.execute` (CompanyAdmin-only seed) | Fulfillment integration 21; Inventory INV-024 legs; SEC-13/INT-052 matrix rows | FUL-036…038 (P1B), FUL-004 (ADR-007), FUL-015/041 + print rendering (P2 scope), B-12; SHP-010 built in SHIP-1 |

### Shipping (SHP) — A4 (P1A built in SHIP-1; P2/P3 deferred)
| ID | Status | Evidence | Tests | Blocker |
|---|---|---|---|---|
| SHP-001 | Complete | Shipping module (Domain/Contracts/Infrastructure); `Carrier` company-wide master + `CarrierService` create/update (permission `shipping.carrier.manage`, unique immutable code, idempotent IDEM-01…05, audit) + `CarrierQueryService`; migration `A4B1InitialShipping` (file-only); P1 manual form has no credential fields (encrypted-credentials leg applies with P2 automated adapters) | Shipping unit 11 + integration 5 | — |
| SHP-010…032 | Complete (P1A) | SHIP-1 built: SHP-010 shipment row per DispatchId (UNIQUE anchor, idempotent `ShippingDispatchedConsumer`, file-only migration `A4B2ShipmentsTracking`), SHP-011 manual tracking number, SHP-013 shipping cost (never touches stock value), SHP-014 status machine, SHP-020/021/022 tracking events + timeline + carrier mapping table, SHP-023 overdue sweep → Exception + audit + `ShipmentException` event + broadcast notification, SHP-030/031 delivery confirm with proof → SO Delivered, SHP-032 failed delivery; HTTP surface `/api/v1/shipping` (15 endpoints), `shipping.shipment.read/manage` CompanyAdmin-only seed (agent defaults) | Shipping integration 25; Fulfillment `SAL_031_SHP_031_AdvanceToDelivered_LegalOnlyFromShipped`; PlatformCore `SHP_023_ShipmentExceptionConsumer_RaisesBroadcastNotification`; SEC-13/INT-052 matrix rows | P2: SHP-002/003/012/024/033 + automated carrier adapters/webhooks; P3: SHP-034 |

### Finance (FIN) — B1/B2
| ID | Status | Evidence | Tests | Blocker |
|---|---|---|---|---|
| FIN-001 | Complete | SupplierInvoice | Finance tests | B-12 (HTTP) |
| FIN-002 | Complete | Unique supplier+invoice# | Finance tests | — |
| FIN-003 | Complete | Three-way match | Finance tests | — |
| FIN-004 | Complete | Supplier invoice statuses | Finance tests | — |
| FIN-005 | Complete | `SupplierInvoiceStatusService.ValidateTransition`: Mismatch→Approved requires `overrideMismatch && reason`; `RequiredPermission` gates Approved on `FinanceInvoiceApprove` (FIN-005) | Finance tests | — |
| FIN-006 | Partial | Approval by amount | Finance tests | ADR-007 |
| FIN-007 | Complete | Credit/debit notes | Finance tests | — |
| FIN-010 | Complete | Supplier payment + RecordingBranchId | Finance tests | — |
| FIN-011 | Complete | Allocate/partial/unallocated | Finance tests | — |
| FIN-012 | Complete | Payment ≤ outstanding unless credit | Finance tests | — |
| FIN-013 | Complete | Duplicate warning | Finance tests | — |
| FIN-014 | Complete | Never delete; reversal | Finance tests | — |
| FIN-015 | Deferred | Threshold approval (P2) | — | — |
| FIN-020 | Complete (service; HTTP blocked) | Auto invoice per dispatch: `CustomerInvoice` created in `InvoiceGenerationService.ProcessGenerationAsync` from the dispatch snapshot (INC2 capture → INC3 creation, `f7bae03`); consumer processes inline after create | Finance unit+integration (FIN_020/027/028 tests) | B-12 (HTTP only) |
| FIN-020a | Complete | Idempotent w.r.t. dispatch: unique `DispatchId` on invoice + generation, per-attempt process key `process:{id}:attempt:{n}` (D6), replay never duplicates invoice/snapshot | Finance tests (FIN_020a) | — |
| FIN-020b | Complete | Never invoice undispatched (generation only from dispatch; snapshot carries dispatched qty only) | Finance tests | — |
| FIN-021 | Complete (service; HTTP blocked) | Lines from frozen SO snapshot (price, prorated discount, tax on dispatched net); final partial absorbs rounding remainder vs frozen SO totals (D8); due date from payment term, 30-day fallback (D5); shipping optional = 0 in P1 | Finance tests (FIN_021) | B-12 (HTTP only) |
| FIN-022 | Complete (service; HTTP blocked) | Financial statuses Draft/Issued/PartiallyPaid/Paid/Void + Overdue derived (`IsOverdue(asOf)`, no stored status) | Finance tests (FIN_022) | B-12 (HTTP only) |
| FIN-023 | Complete (service; HTTP blocked) | Issued invoice has no mutation path (no update/void service method; FIN_023 reflection test); corrections via FIN-025 credit notes (deferred) | Finance tests (FIN_023) | FIN-025 (corrections) |
| FIN-024 | Deferred | PDF/email (P2) | — | — |
| FIN-025 | Complete (service; HTTP blocked) | AR credit note reduces receivable: `CustomerCreditNoteService` create/apply/void (INC2, FIN-CALC-13 cumulative cap, over-open-balance whole-reject on unpaid, Paid→customer credit, exposure decrement on unpaid apply, void blocked if it would reopen Paid — Register 2026-12-15); FIN-CALC-14 credit term active in `AllocateAsync` | Finance tests (FIN_025) | B-12 (HTTP only) |
| FIN-026 | Complete (service; HTTP blocked) | Multiple invoices per SO (one per dispatch) + payment allocation across them (INC4 `AllocateAsync`) | Finance tests (FIN_026) | B-12 (HTTP only) |
| FIN-027 | Complete | Dispatch/invoice separate axes | Finance tests | ADR-013 |
| FIN-028 | Complete | One InvoiceGeneration per dispatch | Finance tests | — |
| FIN-029 | Complete | Financial vs generation status | Finance tests | — |
| FIN-029a | Complete | `InvoiceGenerationService.SkipGenerationAsync`: reason+comment required, `FinanceInvoiceSkip` permission, before/after audit, terminal (FIN-029a) | Finance tests | — |
| FIN-030 | Complete (service; HTTP blocked) | Customer payment record/reverse + `AllocateAsync` (INC4 `ae60f02`): FIN-CALC-14/15 caps, over-balance rejected whole (owner-confirmed 2026-12-15), remainder stays unallocated, exposure decremented same TXN | Finance tests (FIN_030) | B-12 (HTTP only) |
| FIN-031 | Deferred | Online pay (P2) | — | — |
| FIN-032 | Deferred | Provider events (P2) | — | — |
| FIN-033 | Deferred | Reversals (P2) | — | — |
| FIN-034 | Deferred | Reconciliation job (P2) | — | — |
| FIN-035 | Deferred | Overdue reminders (P2) | — | — |
| FIN-036 | Complete | Retry backoff/poison | Finance tests | — |
| FIN-037 | Complete | Monitoring | Finance tests | — |
| FIN-038 | Complete | Manual retry + perm | Finance tests | — |
| FIN-039 | Complete | Reconciliation job; snapshot-less awaiting rows flagged `missing_dispatch_snapshot` (D11, no backfill), awaiting-with-snapshot not flagged | Finance tests | — |
| FIN-040 | Complete | Balance + aging | Finance tests | — |
| FIN-041 | Complete | `CustomerCreditExposure` + `CreditReservation` + `CreditExposureService` (MOD-11/12/13/14/15 base path) | Finance 9 unit + 6 integration | OD-05/ADR-019 (override path only) |
| FIN-045 | Complete | Invoice owning branch (immutable) | Finance tests | — |
| FIN-046 | Complete | Payment recording branch (immutable) | Finance tests | — |
| FIN-047 | Complete | Allocation policy TD-8; auth before replay; per-invoice UPDLOCK; detailed cross-branch audit | Finance 8 unit + 3 integration | — |
| FIN-048 | Complete | Unallocated on payment | Finance tests | — |
| FIN-049 | Complete | 404/403 cross-branch (auth re-checked on replay) | Finance tests | — |
| FIN-050 | Complete | Tax per line | Finance tests | Q-2 |
| FIN-050b | Complete | Q-11 future; cross_branch required | Finance tests | Q-11 |
| FIN-051 | Deferred | FX (P3) | — | — |
| FIN-052 | Complete | Supplier AP mirror (UPDLOCK + RowVersion race fix) | Finance tests | — |
| FIN-060 | Deferred | COGS/margin (P2) | — | — |
| FIN-061 | Deferred | Landed cost (P3) | — | — |
| FIN-070 | Deferred | Export (P3) | — | — |
| FIN-CALC-01 | Complete | Single base currency | Finance tests | ADR-014 |
| FIN-CALC-02 | Complete | decimal money | Finance tests | — |
| FIN-CALC-03 | Complete | Scale USD 2 | Finance tests | Q-1/ADR-014 |
| FIN-CALC-04 | Complete | Qty scale 4 | Finance tests | — |
| FIN-CALC-05 | Complete | Tax-exclusive | Finance tests | — |
| FIN-CALC-06 | Complete | Price→discount→tax order | Finance tests | — |
| FIN-CALC-07 | Complete | Line-level discount P1 | Finance tests | OD-04 |
| FIN-CALC-08 | Complete | Totals = Σ rounded | Finance tests | — |
| FIN-CALC-09 | Complete | Half-away-from-zero | Finance tests | — |
| FIN-CALC-10 | Complete | Percent 6dp | Finance tests | — |
| FIN-CALC-11 | Complete | Posted freeze | Finance tests | — |
| FIN-CALC-12 | Complete | SO prices frozen | Finance tests | — |
| FIN-CALC-13 | Complete | Credit note ≤ total | Finance tests | — |
| FIN-CALC-14 | Complete | Alloc ≤ open balance | Finance tests | — |
| FIN-CALC-15 | Complete | Σ alloc ≤ payment | Finance tests | — |
| FIN-CALC-16 | Complete | Supplier caps | Finance tests | — |

### Reporting (RPT) — B3 (not started)
| ID | Status | Evidence | Tests | Blocker |
|---|---|---|---|---|
| RPT-001…006 | Missing | Reporting module not built | — | B3 slice |
| RPT-010 | Missing | Exec dashboard | — | B3 slice |
| RPT-020 | Missing | Stock level/value | — | B3 slice |
| RPT-030…041 | Deferred | Sales/procurement suites (P2) | — | — |
| RPT-050…060 | Deferred | Fulfillment/shipping KPIs (P2) | — | — |

### Integrations (INT) — A0
| ID | Status | Evidence | Tests | Blocker |
|---|---|---|---|---|
| INT-001 | Complete | Adapter + fake | PlatformCore tests | — |
| INT-002 | Complete | Outbound from outbox | PlatformCore tests | — |
| INT-003 | Complete | Retry backoff + dead-letter | PlatformCore tests | — |
| INT-004 | Complete | Timeouts/breaker | PlatformCore tests | — |
| INT-005 | Deferred | Webhooks (P2) | — | ADR-011 |
| INT-006 | Complete | Integration log | PlatformCore tests | — |
| INT-007 | Complete | Credentials encrypted | PlatformCore tests | — |
| INT-008 | Complete | Health view | PlatformCore tests | — |
| INT-009 | Complete | Rate limits | PlatformCore tests | — |
| INT-010…013 | Deferred | Payment provider (P2) | — | — |
| INT-020…022 | Deferred | Carrier adapters (P2) | — | — |
| INT-030 | Complete | Email queue/fake | PlatformCore tests | Q-5 |
| INT-031 | Deferred | Bounce flag (P2) | — | — |
| INT-040…041 | Deferred | AI provider (P2/P3) | — | — |
| INT-050 | Complete | API keys + scopes | PlatformCore tests | — |
| INT-051 | Deferred | Outbound webhooks (P2) | — | — |
| INT-052 | Complete | OpenAPI from code | PlatformCore tests | — |

### Security (SEC) — A0
| ID | Status | Evidence | Tests | Blocker |
|---|---|---|---|---|
| SEC-01 | Complete | TLS | PlatformCore tests | — |
| SEC-02 | Complete | Strong KDF (PBKDF2 100k) per **Accepted ADR-004** (Identity/KDF parameters). **History: was Partial "no policy" — the P1 requirement is KDF strength only; a password-complexity *policy* is NOT a P1 requirement, so there is no gap. Corrected 2026-12-06.** | PlatformCore tests | — |
| SEC-03 | Complete | Refresh rotation | PlatformCore tests | — |
| SEC-04 | Complete | Rate limiting | PlatformCore tests | — |
| SEC-05 | Complete | Lockout | PlatformCore tests | — |
| SEC-10 | Complete | Re-authorize each request | PlatformCore tests | — |
| SEC-11 | Complete | Object/function/property/branch | PlatformCore tests | Q-C |
| SEC-12 | Complete | IDOR foreign-branch leg now covered for the first branch-owned resource (Sales Order): `SEC_12_IDOR_ForeignBranch_CannotReadOrMutateSalesOrder` proves a foreign-branch user cannot read (query filter → null) or confirm/cancel/edit (branch guard → 404) an order, while the owning branch can. **History: was Partial "first entity A1" — the foreign-branch leg was deferred until a branch-owned resource existed; completed 2026-12-06.** | Sales integration tests | — |
| SEC-13 | Complete | 404/403 policy tests | PlatformCore tests | — |
| SEC-20 | Complete | Secrets from env | PlatformCore tests | — |
| SEC-21 | Complete | Integration creds encrypted | PlatformCore tests | — |
| SEC-22 | Complete | Log redaction | PlatformCore tests | — |
| SEC-23 | Complete | Errors no stack trace | PlatformCore tests | — |
| SEC-24 | Complete | Audit redaction | PlatformCore tests | — |
| SEC-25 | Complete | Retry endpoint perm+idempotency | Finance tests | — |
| SEC-30 | Complete | Audit write path separate | PlatformCore tests | — |
| SEC-31 | Partial | Retention configurable; duration open | PlatformCore tests | Q-8 |
| SEC-40 | Partial | Logo upload exists; scope narrow pending | PlatformCore tests | ADR-011 |
| SEC-50 | Deferred | Webhook signature (P2) | — | ADR-011 |
| SEC-51 | Deferred | Outbound signing (P2) | — | — |
| SEC-60 | Complete | Data minimisation | PlatformCore tests | — |
| SEC-61 | Deferred | Export/delete (P2) | — | — |

### Non-functional (NFR) — A0
| ID | Status | Evidence | Tests | Blocker |
|---|---|---|---|---|
| NFR-001 | Complete | TLS/secrets | PlatformCore tests | — |
| NFR-002 | Complete | OWASP basics | PlatformCore tests | — |
| NFR-003 | Complete | Encrypted secrets/redacted logs | PlatformCore tests | — |
| NFR-004 | Deferred | Dep scanning (P2) | — | — |
| NFR-005 | Deferred | Export/delete (P2) | — | — |
| NFR-010 | Complete | TXN incl outbox | PlatformCore tests | — |
| NFR-011 | Complete | Deterministic real-SQL-Server concurrency tests: `NFR_011_Integration_ConcurrentCreateFromDispatch_NoDoubleInvoice` (FIN-028 unique DispatchId), plus `CONCURRENCY_Integration_*` in Supplier/CustomerPayment/CreditNote/Inventory (no double invoice/reserve/over-allocation) | Finance/Inventory tests | — |
| NFR-012 | Complete | DB constraints | PlatformCore tests | — |
| NFR-013 | Complete | Versioned migrations | PlatformCore tests | — |
| NFR-020 | Deferred | Perf targets (B4) | — | — |
| NFR-021 | Deferred | Availability <300ms (B4) | — | — |
| NFR-022 | Deferred | Dashboards <2s (B4) | — | — |
| NFR-023 | Complete | Paged lists/indexes | PlatformCore tests | — |
| NFR-024 | Deferred | Load harness (P2) | — | — |
| NFR-025 | Deferred | W1–W5 (B4) | — | — |
| NFR-030 | Complete | Health (app/db/jobs) | PlatformCore tests | — |
| NFR-031 | Complete | Structured logs + correlation | PlatformCore tests | — |
| NFR-032 | Complete | Jobs resume idempotent | PlatformCore tests | — |
| NFR-033 | Deferred | Metrics/tracing (P2) | — | — |
| NFR-040 | Complete | Architecture tests | ArchitectureTests | — |
| NFR-041 | Complete | Unit+integration per module | all module tests | — |
| NFR-042 | Complete | Format verified in CI: `dotnet format SupplyForge.slnx --verify-no-changes` step in `.github/workflows/ci.yml` (after Build solution); warnings-as-errors build (CLEANUP-BATCH-1) | CI (ci.yml Verify formatting) | — |
| NFR-043 | Partial | ADRs 1,2,3,4,5,9 done; 6,7,8,10,11 pending | ADR/ | ADR-007/013/014/015/016 |
| NFR-044 | Complete | URL /api/v1 (ADR-006) | PlatformCore tests | — |
| NFR-045 | Complete | Follow ADR-006 | PlatformCore tests | — |
| NFR-050 | Complete | Unit+integration real SQL | all integration tests | — |
| NFR-051 | Complete | ID in test names | all tests | — |
| NFR-052 | Partial | Data generator minimal | PlatformCore tests | — |
| NFR-060 | Complete | Docker Compose | docker-compose | — |
| NFR-061 | Complete | CI runs build + format verify + Host container build (`docker build -f Dockerfile .`) + all test projects on PR/push to main (CLEANUP-BATCH-1, ci.yml) | CI (ci.yml Build Host container image); local docker build exit 0 2026-12-10 | — |
| NFR-062 | Complete | README/runbook/OpenAPI | README | — |
| NFR-070 | Complete | UTC timestamps | PlatformCore tests | — |
| NFR-071 | Deferred | Localization (P2) | — | — |

### Data (DM) — A0
| ID | Status | Evidence | Tests | Blocker |
|---|---|---|---|---|
| DM-1 | Complete | BranchId on branch tables | all module tests | Q-E |
| DM-2 | Complete | decimal money/qty | all module tests | — |
| DM-3 | Complete | Guid surrogate keys (PA-18) | all module tests | — |
| DM-4 | Complete | No cross-schema FKs | ArchitectureTests | — |
| DM-5 | Complete | String status codes | all module tests | — |
| DM-6 | Complete | History via audit/ledger | PlatformCore tests | — |
| DM-7 | Complete | Optimistic concurrency | Inventory tests | — |
| DM-8 | Complete | Finance contracts leaf; Sales no Finance tables | ArchitectureTests | — |

### Global invariants / cross-cutting
| ID | Status | Evidence | Tests | Blocker |
|---|---|---|---|---|
| INV-004 | Complete | Non-negative/double-reserve | Inventory tests; Sales `SAL_041_ConcurrentConfirms_NeverOverReserve` | — |
| BRN-001 | Complete | Branch scope read/write | PlatformCore tests | Q-C |
| BRN-002 | Complete | Enforced reads/writes/lists/jobs | PlatformCore tests | — |
| BRN-003 | Complete | Object-level load-by-id | PlatformCore tests | — |
| BRN-004 | Complete | Function-level deny-by-default | PlatformCore tests | — |
| BRN-005 | Complete | Property-level gating | PlatformCore tests | — |
| BRN-006 | Complete | Lists filter by scope | PlatformCore tests | Q-C |
| BRN-007 | Complete | Jobs re-apply scope | PlatformCore tests | — |
| BRN-008 | Complete | Exports same filters | PlatformCore tests | — |
| BRN-009 | Complete | Last admin not deactivated | PlatformCore tests | — |
| BRN-010 | Complete | Branch/company-wide scope flag | PlatformCore tests | Q-C |
| BRN-011 | Complete | Not exist → 404 | PlatformCore tests | — |
| BRN-012 | Complete | Out-of-scope → 404 | PlatformCore tests | Q-E |
| BRN-013 | Complete | In-scope no perm → 403 | PlatformCore tests | — |
| BRN-014 | Complete | Known in-scope → 403; unauth → 401 | PlatformCore tests | — |
| BRN-020 | Complete | Inter-warehouse transfer | Inventory tests | — |
| BRN-021 | Complete | Inter-branch approval | Inventory tests | — |
| BRN-022 | Complete | In-transit not available | Inventory tests | — |
| BRN-023 | Complete | Destination receive+putaway | Inbound tests | — |
| BRN-024 | Deferred | Discrepancy dual-branch (P2) | — | — |
| MOD-1 | Complete | Module ownership | ArchitectureTests | — |
| MOD-1a | Complete | Shared infra interface-only | ArchitectureTests | — |
| MOD-2 | Complete | Acyclic C/R graph | ArchitectureTests | — |
| MOD-3 | Complete | Atomic state+outbox | PlatformCore tests | — |
| MOD-4 | Complete | Ownership + no Sales→Finance tables | ArchitectureTests | — |
| MOD-5 | Complete | Acyclic deps | ArchitectureTests | — |
| MOD-6 | Complete | Reporting event-only | ArchitectureTests | — |
| MOD-8 | Complete | No broker/MediatR/CQRS | ArchitectureTests | — |
| MOD-9 | Complete | Sales never reads Finance tables | ArchitectureTests | — |
| MOD-11 | Complete | Sales→Finance query contracts | ArchitectureTests | — |
| MOD-12 | Complete | Atomic reserve/release (`CreditExposureService`) | Finance tests | OD-05 (override only) |
| MOD-13 | Complete | Sales calls IReserveCredit (contract impl ready) | Finance tests | OD-05 |
| MOD-14 | Complete | Idempotent reserve/release + version | Finance tests | — |
| MOD-15 | Complete | Authoritative exposure via reserve/release | Finance tests | OD-05 (invoice/pay updates) |
| MOD-TXN-01 | Complete | Ambient TXN joins all module contexts incl. Sales + Shipping. **History: was INCORRECTLY marked Complete before 2026-12-06** — the mechanism existed and was tested for the original 7 contexts, but `SalesDbContext` (and later `ShippingDbContext`) were NOT enlisted, so Sales writes were non-atomic with idempotency/audit. Corrected 2026-12-06 by enlisting Sales + Shipping; `SalesAmbientTransactionTests` (commit+rollback+dispose) now prove it. **Note: this is MOD-TXN-01, NOT PLT-013 (password reset, a separate pending item).** | PlatformCore tests | — |
| IDEM-01 | Complete | Idempotency key claim | PlatformCore tests | — |
| IDEM-02 | Complete | Payload hash | PlatformCore tests | — |
| IDEM-03 | Complete | Replay no-op | PlatformCore tests | — |
| IDEM-04 | Complete | Payload mismatch | PlatformCore tests | — |
| IDEM-05 | Complete | In-progress reject | PlatformCore tests | — |
| IDEM-07 | Complete | Dispatch-id idempotency | Finance tests | — |
| OUT-01…07 | Complete | Outbox owned by Integrations, written in the publisher's TXN (OUT-01); at-least-once with `InboxMessage` dedupe + `ClaimId` fencing + lease reclaim (OUT-02); retry backoff + dead-letter + `RetryDeadLetterAsync` manual retry (OUT-03); event carries id/type/version/occurred/correlation/causation/branch/payload (OUT-04/06); `Version` field (OUT-05); in-process consumers, no broker (OUT-07). **History: was INCORRECTLY marked Partial "columns incomplete" — the columns (CausationId/BranchId/NextAttemptAt/ClaimedAt/ClaimId) and dispatcher are complete; corrected 2026-12-06.** | PlatformCore tests | — |
| D-1…D-25 | Resolved | See `12-decisions-adr-index.md` | — | — |
| Q-1…Q-14 | Default/Open | See `13-open-questions.md` | — | various |

> Ranges in the PRD (AI-001…009, RPT-030…041, INT-010…013, etc.) are expanded to their explicit
> grouped scope per `appendix-c-id-aliases.md`; they remain Deferred (P2/P3) and are not
> individually decomposed because the PRD does not specify a per-ID breakdown.

---

## 5. Recommended owner action

1. Decide the **Category A** blockers first — **OD-05/ADR-019 and Q-E** — these alone gate the
   start of any A3 code (Q-C is **Accepted** per Decision Register §8 and no longer gates).
2. Decide **Category B** (ADR-007, OD-04) before the specific Sales requirements they gate
   (INV-041/INB-001 approval path, SAL-022); other A3 requirements may proceed.
3. Decide **Category C** (B-12) before exposing Inbound/Finance over HTTP; service-layer A3 work
   is not blocked by it.
4. **Category D** (ADR-015, ADR-014, ADR-013/016, OD-02/017, OD-07/020, ADR-011, all Q-defaults)
   may remain defaults; confirm before their named slice.
5. Note the remaining INB gap: **INB-043** (supplier rejection reporting, B3). **INB-042 is now
   Complete** (Finance consumption implemented and tested). See §6 for the one owner brief on the
   credit-note scope ambiguity.

Until Category A is decided, A3 must not start, and A1 acceptance stays open.
No PRD text, ADR, or code was changed by this review; all uncommitted work is preserved.

---

## 6. Owner brief — INB-042 credit/debit note scope (non-blocking)

**Question:** When Inbound notifies Finance of a shipped supplier return (INB-042), should Finance
**auto-create** a supplier credit/debit note, or only **record the expectation** and let an
Accountant raise the note manually (FIN-007)?

**Why it is ambiguous:** INB-042 says "Notifies Finance to expect credit/debit note." The
`SupplierReturnPosted` event carries no amount, note number, or supplier-invoice linkage — all of
which FIN-007 requires to create a `CreditNote`. Auto-creating one would require inventing
financial business rules (amount source, WAC vs. supplier-credit variance per WAC-06/Q-12, invoice
matching), which the PRD does not specify.

**What was implemented (unambiguous part):** Finance now consumes `SupplierReturnPosted` and records
exactly one `SupplierReturnExpectation` (status `Expected`) per supplier return — the notification /
expectation contract INB-042 actually states. Idempotent, audited, branch-safe, transactional.

**Options for the owner:**
- (a) **Keep manual** (current): expectation recorded; Accountant raises the credit/debit note under
  FIN-007 with real amounts. No invented rules. **Recommended.**
- (b) Auto-create a Draft `CreditNote` with amount = return qty × WAC at ship (WAC-06), linked to the
  supplier (no invoice until matched). Requires accepting WAC-06 as the amount source and a new
  permission/flow.
- (c) Auto-create only when a supplier invoice is later matched (defer to B2 three-way match).

**Stays blocked:** only option (b)/(c) behaviour; the notification/consumption contract is done and
does not block A3.

## 7. Owner brief additions — FIN-020 CustomerInvoice generation gaps (B1-CLOSEOUT, 2026-12-09)

> **Resolved 2026-12-15 by FIN-020 INC1–INC3** (`5e12d1b`, `f7bae03`): item 1 — creation
> failure inside `ProcessGenerationAsync` marks `Failed` in a fresh TXN (rowversion-guarded)
> and rethrows; item 2 — per-attempt process key `process:{id}:attempt:{n}` (D6); item 3 — DB
> CHECK `CK_InvoiceGeneration_Succeeded_HasInvoice` added in INC1 (file-only migration,
> not yet applied to dev DB). Item 4 retention alignment stands. FIN-020 definitions D1–D11
> approved 2026-12-14 (see `docs/Decision Register.md`). Text below kept as the historical brief.

No standalone FIN-020 brief file existed in the repo at 2026-12-09 (verified with
`git ls-files`); these FIN-020 items are recorded here, following the §6 precedent, and in
`docs/B1-PROGRESS.md` §4. Documented only — none of this was implemented in B1-CLOSEOUT, and
FIN-020 itself stays blocked on the D-14 → Fulfillment → Dispatch → Shipping chain (`docs/DECISION-ROADMAP.md` D4).

**1. Failed path is never set (FIN-037/038/039).** No production code path assigns
`InvoiceGenerationStatus.Failed`: a 2026-12-09 grep of `src/` found only reads (the retry guard in
`InvoiceGenerationService`, `InvoiceGenerationQueryService`, `InvoiceReconciliationQueryService`);
tests insert `Failed` rows directly. So the FIN-037 monitoring, FIN-038 retry and FIN-039
reconciliation `Failed` handling is currently only test-reachable.
*Owner decision needed:* which component sets `Failed`, and when (e.g. FIN-020 `CustomerInvoice`
creation failure inside `ProcessGenerationAsync`, or a sweep that fails stale `Pending` rows)?

**2. Retry reuses the `process:{id}` idempotency key (FIN-038, IDEM-07).**
`RetryGenerationAsync` claims `retry:{dispatchId}`, resets `Failed → NotStarted`, then delegates to
`ProcessGenerationAsync`, which claims `invoice-generation:{user}:process:{invoiceGenerationId}`.
If that process key is already `Completed` (the normal first-process path), the retry replays
`AlreadyCompleted` without reprocessing and the generation stays `NotStarted`.
*Owner decision needed:* per-attempt process key, resetting the process key on retry, or another
scheme — to be settled together with item 1 (retry is unreachable in production until something
sets `Failed`).

**3. DB CHECK for `Succeeded ⇒ CustomerInvoiceId IS NOT NULL` (FIN-027).** B1-CLOSEOUT added the
entity-level guard (`InvoiceGeneration.MarkSucceeded()` throws when `CustomerInvoiceId` is null)
and fixed the `AwaitingInvoice` audit action, but deliberately did **not** add a database CHECK —
that needs a migration and separate owner approval.
*Owner decision needed:* approve a Finance migration adding
`CHECK (Status <> Succeeded OR CustomerInvoiceId IS NOT NULL)` (it would also catch direct writes;
FIN-039's `missing_customer_invoice` mismatch exists because such rows are currently insertable),
or accept the entity-only guard.

**4. Retention side-effect of the IDEM-05 alignment (IDEM-05/06).** B1-CLOSEOUT switched
`ProcessGenerationAsync`/`RetryGenerationAsync` from the retention-aware claim to
`TryClaimOrReplayAsync` (wait-and-replay, same pattern as `SupplierPaymentService.AllocatePaymentAsync`).
The real Platform Core store's replay path uses the 72-hour default retention, whereas the previous
retention-aware claim used 7 days for these dispatch→invoice keys (`CreateFromDispatchAsync`/
`SkipGenerationAsync` still use the 7-day retention-aware claim).
*Owner decision needed:* confirm the 72-hour retention for process/retry keys is acceptable, or
ask for a retention-aware wait-and-replay claim instead.