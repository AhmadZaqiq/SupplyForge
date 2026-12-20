# SupplyForge — Owner Approval Checklist

Status: **DRAFT — no decision here is Accepted. Nothing grants approval.**
Prepared 2026-12-07. Every statement below is verified against `docs/prd/`,
`docs/Decision Register.md`, `docs/OWNER-DECISIONS-REVIEW.md`, `docs/DECISION-ROADMAP.md`,
the `ADR/` files, and `docs/D-14-RESERVATION-DECISION-BRIEF.md`.

How to use: for each decision, mark **Approve / Reject / Request changes**, then sign the
**Approval statement**. The approval statement is deliberately narrow — it authorizes only
the listed requirement IDs and nothing else.

---

## Summary table

| Decision | Recommendation | Independent? | P1 impact | Status |
|---|---|---|---|---|
| ADR-007 Approval engine (Option B) | Approve | Yes | High — A1/A2 gate (INV-041, BRN-020…023, PRC-003) | Proposed |
| ADR-014 Currency USD scale 2 | Approve | Yes | High — money-code sign-off | Proposed |
| ADR-013 Dispatch stays billable | Approve | Yes | High — B1 billing policy | Proposed |
| ADR-015 PO cancel/revised → Inbound | Approve | Yes | Medium — INB-004/005 (A2) | Proposed |
| ADR-011 Logo scope; SEC-50/INT-005 → P2 | Approve | Yes | Medium — SEC-40 (A1) | Proposed |
| ADR-016 Invoiced counters (dormant) | Approve | Yes (dormant) | Low now — PRC-055 at B2 | Proposed |
| D-14 Reservation design (5 sign-offs) | Approve | Yes (largest) | High — SAL-041/050/052, INV-020…026, FUL, SHP | Implemented-unapproved |
| Q-E Null branch scope fail-closed | Approve (system ctx) | Yes | Medium — BRN-001…014 + seed | Open |
| B-12 Inbound/Finance HTTP endpoints | Approve (expose) | Yes | Medium — INB/FIN reachability | Open |
| OD-05 / ADR-019 Credit override | Approve (perm+reason+audit) | Yes (needs MOD-12 ✓) | High — SAL-061 (A3) | Proposed |
| OD-04 Line-discount approval | Approve (order-total only) | Needs ADR-007 | Medium — SAL-022 (A3) | Open |
| OD-02 / ADR-017 PO partial-close | Approve | Needs ADR-015 | Medium — PRC-054, INB-006, INV-064 | Proposed |
| OD-07 / ADR-020 GR decrements incoming | Approve (same TXN) | Yes | Medium — INV-065 (A2) | Proposal |
| OD-03 / ADR-018 WAC late-reversal | Decide before A1 costing | Yes | Medium — WAC-07/11 | Open |
| Q-8 Audit retention duration | Defer (default) | Yes | Low — SEC-31 (B4) | Open-PO |

P2/P3 (not immediate blockers, listed for completeness only): SEC-50, INT-005 (P2 waiver,
ADR-011); RPT-005/030–060 (P2); PLT-033 delegation/escalation (P2); INT-010…022/031/040…041
(P2/P3). These are **not** on the critical path and require no approval now.

---

## P1 — Independent, high-impact (approve first)

### ADR-007 — Approval engine (Option B)

1. **Problem it solves:** A1's acceptance gate and every approval-gated transition
   (INV-041, BRN-020…023 inter-branch transfers, PRC-003 requisitions, FIN-006) have no
   accepted mechanism. The engine is implemented as "Option B" but the ADR is only Proposed.
2. **Proposed decision (plain language):** Approve a *per-document* approval model: each
   document type (Adjustment, Transfer, Requisition) keeps its own status machine
   (`Draft → PendingApproval → Approved/Rejected`) plus `CreatedByUserId`/`ApprovedByUserId`;
   approval requires `approval.approve`, the approver ≠ creator, and (inter-branch) access to
   both branches or company-wide. Thresholds are code constants (P1).
3. **Alternatives:** (A) generic configurable `ApprovalPolicy`/`ApprovalStep` engine; (B)
   per-document states + role checks **[recommended]**; (C) adjustment-only minimal stub.
4. **Recommendation & rationale:** **Approve Option B.** It clears the A1 gate and A2
   requisitions without over-engineering; reuses existing status machines; defers only P2
   (configurable policies, PLT-033 delegation). Implementation already matches and is green.
5. **Risks:** Approving → thresholds are code constants (not admin-configurable) until P2;
   adding a new document type needs code. Rejecting → A1 gate stays open, INV-041/BRN-021/
   PRC-003 stay blocked, rework risk if redesigned later.
6. **PRD IDs unlocked:** INV-041, BRN-020, BRN-021, BRN-022, BRN-023, PRC-003,
   PLT-030/031/032/034 (P1A subset), FIN-006.
7. **Dependencies:** None (Q-9 threshold numbers plug in later).
8. **Independent?** Yes.

**Owner decision:** Approve / Reject / Request changes.
**Approval statement:** Approving ADR-007 authorizes implementing the approval engine as
Option B (per-document status machines with `CreatedByUserId`/`ApprovedByUserId`,
code-constant thresholds, single `approval.approve` permission, both-or-company inter-branch
routing) for INV-041, BRN-020…023, PRC-003, and FIN-006 only; it does not authorize
configurable approval policies, delegation/escalation (PLT-033, P2), or any other module.

### ADR-014 — Base currency USD scale 2

1. **Problem:** Money code is already written on default TD-1 (USD, scale 2) but no ADR file
   records it; further money work needs an accepted mechanism.
2. **Proposed decision:** Record the in-force default — base currency **USD**, scale **2**,
   tax-exclusive, discount-then-tax, half-away-from-zero line rounding. Non-USD is a future
   Q-1 change (new ADR).
3. **Alternatives:** (A) document the in-force default **[recommended]**; (B) make scale
   configurable now; (C) leave undocumented.
4. **Recommendation & rationale:** **Approve A.** Zero code change; removes the undocumented-
   default audit gap; Q-1 locale stays open and non-blocking.
5. **Risks:** Approving → none (behaviour unchanged). Rejecting → money code proceeds on an
   undocumented default; B2/B3 financial work has no accepted scale.
6. **PRD IDs unlocked:** FIN-CALC-03/05/06/09 evidence; money-code sign-off (A-1, TD-1).
7. **Dependencies:** None.
8. **Independent?** Yes.

**Owner decision:** Approve / Reject / Request changes.
**Approval statement:** Approving ADR-014 authorizes recording USD scale 2 (tax-exclusive,
discount-then-tax, half-away-from-zero line rounding) as the accepted base-currency mechanism
for existing money code only; it does not authorize any non-USD currency, locale change, or
new money behaviour.

### ADR-013 — Dispatch remains billable

1. **Problem:** If a dispatch commits and the SO is later cancelled before invoice generation,
   the PRD resolves "invoice anyway" (Q-14) but no ADR records it; B1 is already coded on it.
2. **Proposed decision:** A committed dispatch **remains billable** and is **not** auto-Skipped
   on later SO cancel; correction is via the approved credit-note/reversal process (SAL-052 /
   FIN-007). Manual Skip stays permissioned + audited (FIN-029a).
3. **Alternatives:** (A) dispatch billable, correct via credit note **[recommended]**; (B)
   auto-skip on cancel; (C) silent void.
4. **Recommendation & rationale:** **Approve A.** Matches the PRD resolution; keeps revenue
   tied to the physical dispatch; reuses FIN-007; no code change.
5. **Risks:** Approving → none. Rejecting → B1 billing policy unaccepted; a future change
   would need a new ADR (window closed).
6. **PRD IDs unlocked:** FIN-029a, FUL-036…038 billing policy, B1 gate.
7. **Dependencies:** None (relies on FIN-007 implemented).
8. **Independent?** Yes.

**Owner decision:** Approve / Reject / Request changes.
**Approval statement:** Approving ADR-013 authorizes the rule that a committed dispatch stays
billable and is corrected only via credit note/reversal (never auto-skipped or silently
voided) for FIN-029a and FUL-036…038 only; it does not authorize any change to the manual
Skip permission or to cancellation of un-dispatched orders.

### ADR-015 — PO cancel/revised → Inbound expected delivery

1. **Problem:** When a PO is cancelled/revised, Inbound's open expected delivery must react,
   but the exact mechanism is unspecified.
2. **Proposed decision:** Inbound subscribes via **outbox** to `PurchaseOrderCancelled`
   (cancel the open expected delivery **iff nothing received**) and `PurchaseOrderRevised`
   (update lines/dates and remaining qty, **clamped so ordered ≥ received**).
3. **Alternatives:** (A) event-driven via outbox **[recommended]**; (B) Procurement calls an
   Inbound command same-TXN; (C) hybrid.
4. **Recommendation & rationale:** **Approve A.** Keeps modules decoupled (MOD-4); idempotent;
   INB-006/OD-02 reuse the same subscription.
5. **Risks:** Approving → eventual-consistency lag (acceptable). Rejecting → expected delivery
   goes stale on PO cancel/revise; INB-004/005 blocked.
6. **PRD IDs unlocked:** INB-004, INB-005, INV-063.
7. **Dependencies:** Procurement publishing the two events via outbox (A2).
8. **Independent?** Yes.

**Owner decision:** Approve / Reject / Request changes.
**Approval statement:** Approving ADR-015 authorizes Inbound to consume
`PurchaseOrderCancelled`/`PurchaseOrderRevised` via the outbox to cancel (only if nothing
received) or revise (clamped to received) its expected delivery for INB-004/005/INV-063 only;
it does not authorize PO partial-close (OD-02) or any synchronous cross-module write.

### ADR-011 — SEC-40 narrowed to logo; SEC-50/INT-005 → P2

1. **Problem:** SEC-40 (P1A) logo upload and the P2 waiver for webhooks (SEC-50/INT-005) have
   no accepted scope decision.
2. **Proposed decision:** SEC-40 is P1A **narrowed to the company-logo case** (authenticated
   upload, non-public retrieval, type/size limits). SEC-50/INT-005 are **P2** with a documented
   waiver (no P1 inbound webhook source exists).
3. **Alternatives:** (A) narrow SEC-40 + waive SEC-50/INT-005 **[recommended]**; (B) full file
   handling + webhook signature in P1; (C) drop SEC-40.
4. **Recommendation & rationale:** **Approve A.** Smallest P1 surface; no unused security
   scaffolding; MD-001 lists a company logo.
5. **Risks:** Approving → broader file handling is out of P1. Rejecting → SEC-40 stays Partial;
   or P1 builds unused webhook security.
6. **PRD IDs unlocked:** SEC-40 (narrowed); SEC-50/INT-005 waiver.
7. **Dependencies:** None.
8. **Independent?** Yes.

**Owner decision:** Approve / Reject / Request changes.
**Approval statement:** Approving ADR-011 authorizes SEC-40 as company-logo upload only
(authenticated, non-public retrieval, type/size limits) and records SEC-50/INT-005 as P2
waived; it does not authorize general file upload or any inbound webhook signature in P1.

### ADR-016 — PRC-055 invoiced counters (dormant)

1. **Problem:** PRC-055 invoiced-counter activation is tied to B2; no ADR records the mechanism.
2. **Proposed decision:** PO lines carry a **dormant** `InvoicedQty` column from A2; **Finance
   increments it via the Procurement R contract** when an invoice line is issued (FIN-020),
   idempotently keyed by invoice line id. Until B2 it stays 0.
3. **Alternatives:** (A) dormant column + Finance increments at B2 **[recommended]**; (B)
   compute invoiced qty on read by joining Finance; (C) defer the column to B2.
4. **Recommendation & rationale:** **Approve A.** Matches PRD; no premature coupling;
   additive/idempotent. **Independent but dormant** — approving now has no immediate P1
   impact; PRC-055 completes only at B2 after FIN-020. (This resolves the prior roadmap
   discrepancy: ADR-016 *is* independently approvable; it is simply dormant until B2.)
5. **Risks:** Approving → double-count risk mitigated by invoice-line-id key. Rejecting → PRC-055
   activation gate remains; a later migration would be needed if the column is deferred.
6. **PRD IDs unlocked:** PRC-055 (activation at B2), PRC-058.
7. **Dependencies:** FIN-020 (CustomerInvoice) at B2 for activation; the *decision* has none.
8. **Independent?** Yes (mechanism), dormant until B2.

**Owner decision:** Approve / Reject / Request changes.
**Approval statement:** Approving ADR-016 authorizes a dormant `InvoicedQty` PO-line column
from A2 that Finance increments via the Procurement R contract (idempotent by invoice line id)
when invoices issue at B2, for PRC-055/PRC-058 only; it does not authorize creating invoices or
activating the counter before B2/FIN-020.

---

## P1 — Largest single decision

### D-14 — Reservation design (five sign-offs)

1. **Problem:** Stock reservation (INV-020…026) is implemented as an unapproved draft; the
   business/design choices must be accepted before it can be activated and before
   Sales/Fulfillment/Shipping depend on it. Full evidence: `docs/D-14-RESERVATION-DECISION-BRIEF.md`.
2. **Proposed decision (the five):**
   - (a) **Locking:** Option 2+ — `UPDLOCK,ROWLOCK,HOLDLOCK`, sorted, 1205 retry.
   - (b) **FIFO:** `SalesOrder.ConfirmedAt` (once, immutable) + tie-break `(SalesOrderId, SalesOrderLineId)`.
   - (c) **Partial reservation + backorder** (INV-023) + BackorderAllocator triggers.
   - (d) **`StockBalance.Reserved` cache** + reconciliation invariant.
   - (e) **Same-branch default** + cross-branch permission policy.
3. **Alternatives:** per-item alternatives are in the D-14 brief §§3–9 (e.g., lock ordering,
   FIFO key, cache vs recompute).
4. **Recommendation & rationale:** **Approve all five as specified in the D-14 brief §14.**
   They are the verified design; implementation acceptance criteria (§11b) are separate and do
   not block design approval.
5. **Risks:** Approving → activates the reservation-dependent chain (SAL-041, FUL, SHP) and the
   D-14 draft becomes implementable. Rejecting → reservation stays blocked; the whole
   Sales→Fulfillment→Shipping→Invoice chain cannot start.
6. **PRD IDs unlocked:** INV-020, INV-021, INV-022, INV-023, INV-024, INV-025, INV-026, INV-063;
   and (downstream) SAL-041, SAL-050/052-reservation, SAL-044, FUL-001…040, SHP-010…032.
7. **Dependencies:** None to start; it gates the chain (Fulfillment → Dispatch → Shipping → Invoice).
8. **Independent?** Yes (largest).

**Owner decision:** Approve / Reject / Request changes.
**Approval statement:** Approving D-14 authorizes the reservation **design** — Option 2+ locking
(`UPDLOCK,ROWLOCK,HOLDLOCK`, sorted, 1205 retry), FIFO = `SalesOrder.ConfirmedAt` +
`(SalesOrderId,SalesOrderLineId)` tie-break, partial reservation + backorder (INV-023) with
BackorderAllocator triggers, the `StockBalance.Reserved` cache + reconciliation invariant, and
same-branch default + cross-branch permission policy — for INV-020…026 and their downstream
Sales/Fulfillment/Shipping consumers only; it does not authorize implementation acceptance
(§11b) or any unrelated module.

---

## P1 — Security / reachability

### Q-E — Null branch scope fail-closed

1. **Problem:** A user with no branch scope must fail closed for normal requests, but
   seed/migration need system-level access; no resolution chosen.
2. **Proposed decision:** Normal requests with null scope **fail closed**; an **explicit
   system/internal context** bypasses scope **only** for seeding/migration.
3. **Alternatives:** (A) explicit system context for seed/migration **[recommended]**; (B)
   dedicated system user with company-wide; (C) fail closed everywhere, seed via raw SQL.
4. **Recommendation & rationale:** **Approve A.** Clean separation; reuses the existing model;
   not brittle.
5. **Risks:** Approving → null-scope 404/403 tests + seed path. Rejecting → seed/migration
   blocked or brittle raw-SQL seeding.
6. **PRD IDs unlocked:** BRN-001…014 (null-scope leg), SEC-10, seeding (Q-3).
7. **Dependencies:** Q-C (Accepted).
8. **Independent?** Yes.

**Owner decision:** Approve / Reject / Request changes.
**Approval statement:** Approving Q-E authorizes null-branch-scope requests to fail closed
(404/403) and an explicit system context to bypass scope for seeding/migration only, for
BRN-001…014 and SEC-10; it does not authorize any runtime bypass for normal user requests.

### B-12 — Inbound/Finance HTTP endpoints

1. **Problem:** Inbound and Finance are service-layer only; the Host boots but these modules
   are unreachable over HTTP, so they cannot be tested end-to-end.
2. **Proposed decision:** Expose Inbound/Finance endpoints now with a defined permission matrix
   (at minimum the supplier-return + goods-receipt paths needed for A2/A3 demos).
3. **Alternatives:** (A) expose now with permission matrix **[recommended]**; (B) keep
   service-only until B1/B2; (C) read-only first.
4. **Recommendation & rationale:** **Approve A.** Makes modules usable/demoable; needs the
   PLT-020 permission matrix settled as part of the decision.
5. **Risks:** Approving → endpoint + permission-matrix work. Rejecting → modules untestable
   end-to-end.
6. **PRD IDs unlocked:** INB/FIN HTTP reachability; BRN-011…014 404/403, SEC-10…13, NFR-002.
7. **Dependencies:** PLT-020 permission matrix.
8. **Independent?** Yes.

**Owner decision:** Approve / Reject / Request changes.
**Approval statement:** Approving B-12 authorizes exposing Inbound/Finance HTTP endpoints with
a defined permission matrix (supplier-return + goods-receipt paths at minimum) for INB/FIN
reachability and BRN-011…014/SEC-10…13 only; it does not authorize new business behaviour.

---

## P1 — Dependent / tail decisions

### OD-05 / ADR-019 — Credit override contract (SAL-061)

1. **Problem:** How a caller overrides a failed credit check (permission, reason, audit,
   exposure adjustment) is a proposed ADR (019), not accepted; A3 credit orchestration needs it.
2. **Proposed decision:** Override only with `finance.credit.override` permission + reason +
   audit, validated by the Finance credit-reservation contract (MOD-12/15).
3. **Alternatives:** (A) accept ADR-019 as-is; (B) fail-closed, no override in P1 (TD-3); (C)
   permission + reason + audit **[recommended]**.
4. **Recommendation & rationale:** **Approve C.** Enables legitimate hold-release; matches
   MOD-12/15; auditable.
5. **Risks:** Approving → SAL-061 implementable. Rejecting → fail-closed blocks legitimate
   orders; SAL-061 blocked.
6. **PRD IDs unlocked:** SAL-061.
7. **Dependencies:** MOD-12 (exists) — independent of D-14.
8. **Independent?** Yes.

**Owner decision:** Approve / Reject / Request changes.
**Approval statement:** Approving OD-05/ADR-019 authorizes a credit override gated by
`finance.credit.override` + reason + audit through the Finance credit-reservation contract for
SAL-061 only; it does not authorize overriding any other financial control.

### OD-04 — Line-discount approval detail (SAL-022)

1. **Problem:** Whether/how line discounts above a threshold require approval is unspecified.
2. **Proposed decision:** Line-level discount always allowed in P1; approval applies to the
   **order total** only.
3. **Alternatives:** (A) line always allowed, approval on order total **[recommended]**; (B)
   per-line threshold approval; (C) no discount approval in P1.
4. **Recommendation & rationale:** **Approve A.** Simplest; matches FIN-CALC-07 (line-level only
   in P1).
5. **Risks:** Approving → SAL-022 implementable. Rejecting → A3 discount/approval blocked.
6. **PRD IDs unlocked:** SAL-022.
7. **Dependencies:** ADR-007 (approval engine).
8. **Independent?** No — needs ADR-007.

**Owner decision:** Approve / Reject / Request changes.
**Approval statement:** Approving OD-04 authorizes line-level discounts without per-line
approval and order-total approval only, for SAL-022 only; it does not authorize per-line
discount approval or any change to FIN-CALC-07.

### OD-02 / ADR-017 — PurchaseOrderClosed partial-close (PRC-054, INB-006, INV-064)

1. **Problem:** Mechanism for closing remaining expected qty after partial receipt is proposed
   (017).
2. **Proposed decision:** Accept ADR-017; reuse the ADR-015 outbox subscription; partial-close
   only when nothing further is expected.
3. **Alternatives:** (A) accept ADR-017 reusing ADR-015 **[recommended]**; (B) leave open.
4. **Recommendation & rationale:** **Approve A.** Reuses the cancel/revise subscription; no new
   mechanism.
5. **Risks:** Approving → PRC-054/INB-006/INV-064 implementable. Rejecting → PO close path
   blocked.
6. **PRD IDs unlocked:** PRC-054, INB-006, INV-064.
7. **Dependencies:** ADR-015 (PO events).
8. **Independent?** No — needs ADR-015.

**Owner decision:** Approve / Reject / Request changes.
**Approval statement:** Approving OD-02/ADR-017 authorizes a `PurchaseOrderClosed` partial-close
event consumed via the ADR-015 subscription for PRC-054/INB-006/INV-064 only; it does not
authorize closing a PO with received-but-uninvoiced quantities.

### OD-07 / ADR-020 — GR decrements incoming same TXN (INV-065)

1. **Problem:** Whether goods receipt decrements the incoming projection in the same
   transaction is a proposal (020).
2. **Proposed decision:** Accept ADR-020 — GR decrements the incoming projection in the **same
   transaction** (matches INB-025 "one TXN").
3. **Alternatives:** (A) same-TXN decrement **[recommended]**; (B) async projection update.
4. **Recommendation & rationale:** **Approve A.** Atomic; matches INB-025.
5. **Risks:** Approving → INV-065 implementable. Rejecting → incoming-projection drift risk.
6. **PRD IDs unlocked:** INV-065.
7. **Dependencies:** None.
8. **Independent?** Yes.

**Owner decision:** Approve / Reject / Request changes.
**Approval statement:** Approving OD-07/ADR-020 authorizes goods receipt to decrement the
incoming projection in the same transaction for INV-065 only; it does not authorize any
asynchronous or cross-module write.

### OD-03 / ADR-018 — WAC late-reversal eligibility (WAC-07, WAC-11)

1. **Problem:** Whether a **late** WAC reversal is allowed and how it affects the pool/membership
   is unspecified; needed **before A1 costing**.
2. **Proposed decision:** Define late-reversal eligibility and pool/membership/reversal/concurrency
   rules in ADR-018 (owner to choose eligibility window).
3. **Alternatives:** (A) allow late reversal with pool recompute; (B) disallow late reversal
   (reverse only in-period); (C) allow with a bounded window.
4. **Recommendation & rationale:** **Decide before A1 costing** — the choice affects the WAC
   pool design; recommend (C) bounded window to bound recompute cost (owner to set the window).
5. **Risks:** Approving → WAC-07/11 implementable. Rejecting/delaying → A1 costing blocked.
6. **PRD IDs unlocked:** WAC-07, WAC-11.
7. **Dependencies:** None (but gates A1 costing).
8. **Independent?** Yes.

**Owner decision:** Approve / Reject / Request changes.
**Approval statement:** Approving OD-03/ADR-018 authorizes the chosen late-reversal eligibility
and WAC pool/membership/reversal/concurrency rules for WAC-07/WAC-11 only; it does not
authorize any change to already-posted WAC layers.

---

## P1 tail / non-blocking (recorded, no action needed now)

### Q-8 — Audit retention duration

1. **Problem:** Audit-log retention duration is open; a configurable default applies.
2. **Proposed decision:** Keep the configurable default until the owner sets a duration (B4).
3. **Alternatives:** (A) defer with default **[recommended]**; (B) set a fixed duration now.
4. **Recommendation & rationale:** **Defer.** SEC-31 is already Partial with a configurable
   default; no P1 blocker.
5. **Risks:** Deferring → none for P1. Setting now → premature.
6. **PRD IDs unlocked:** SEC-31 (duration) — not a P1 blocker.
7. **Dependencies:** None.
8. **Independent?** Yes (low priority).

**Owner decision:** Approve / Reject / Request changes.
**Approval statement:** Deferring Q-8 authorizes keeping the configurable audit-retention
default for SEC-31 until B4; it does not authorize any change to what is audited.

---

## What is already done (no decision needed)

Implemented-but-unapproved (D-14 draft, Sales Confirm credit path) and Complete items are in
`docs/OWNER-DECISIONS-REVIEW.md`. OUT-01…07, SEC-12, SEC-02 were corrected to Complete on
2026-12-06; IDEM-06 flakiness was fixed. B3 Reporting is P1B, fully specified, and **not**
owner-blocked (future milestone after B1/B2 data).