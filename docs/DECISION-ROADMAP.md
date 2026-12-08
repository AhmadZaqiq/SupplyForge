# SupplyForge — Owner Decision Roadmap

Status: **DRAFT — decision-readiness package. No decision here is Accepted.**
Prepared 2026-12-06. Source of truth: `docs/prd/` (requirements), `docs/Decision Register.md`
(tracking), `docs/OWNER-DECISIONS-REVIEW.md` (matrix), `ADR/` (mechanisms).

This roadmap removes ambiguity so implementation can proceed **immediately** when the
owner approves. It does not grant approval. D-14 has its own brief
(`docs/D-14-RESERVATION-DECISION-BRIEF.md`); this roadmap reuses it, not duplicates it.

---

## 1. Decisions that unblock the largest P1 groups (approve first)

These are **independent** (no other decision gates them) and each unlocks a whole
requirement group. Approving the first five clears every *non*-D-14, non-Finance-invoice
P1 blocker; the sixth (ADR-016) is independent but dormant until B2 (see §5).

| # | Decision | ADR | Unlocks (requirement IDs) | Stage |
|---|---|---|---|---|
| 1 | **Approval engine = Option B** (per-document states + role checks, code-constant thresholds, single `approval.approve`, both-or-company inter-branch) | ADR-007 (Proposed) | INV-041, BRN-020…023, PRC-003, PLT-030/031/032/034 (P1A subset) | A1/A2 gate |
| 2 | **Base currency USD scale 2** (record in-force default; locale Open-PO) | ADR-014 (Proposed) | Money-code sign-off; FIN-CALC-03/05/06/09 evidence | Before B2 |
| 3 | **Dispatch stays billable** (no auto-skip on cancel; correct via credit note) | ADR-013 (Proposed) | FIN-029a, FUL-036…038 billing policy, B1 gate | B1 (window closed) |
| 4 | **PO cancel/revised → Inbound** (cancel iff nothing received; revise clamped to received) | ADR-015 (Proposed) | INB-004, INB-005, INV-063 | A2 |
| 5 | **SEC-40 narrowed to logo; SEC-50/INT-005 → P2** | ADR-011 (Proposed) | SEC-40 (narrowed), SEC-50/INT-005 waiver | A1 |

Also independent, lower blast radius:
| 6 | **PRC-055 invoiced counter dormant from A2, Finance increments at B2** | ADR-016 (Proposed) | PRC-055 (activation at B2) | A2/B2 |

## 2. Decisions that depend on other decisions (the chain)

Approve in this order; each depends on the prior.

| Order | Decision | Depends on | Unlocks |
|---|---|---|---|
| D1 | **D-14 reservation design** (§14 five sign-offs) | — (independent, but largest) | SAL-041, SAL-050/052-reservation, SAL-044, INV-020…026, INV-063 |
| D2 | **Fulfillment module** (pick/pack/dispatch) | D1 (needs reservations) | FUL-001…040, FUL-036…038 |
| D3 | **Dispatch consumes reservation** (INV-026) + **Shipping** | D1, D2 | SHP-010…032, INV-026 |
| D4 | **FIN-020 CustomerInvoice** (+ owner brief) | D3 (invoice per dispatch; ADR-013) | FIN-020/021/022/023/025/026/030, PRC-055 activation |
| D5 | **OD-05 / ADR-019 credit override contract** | MOD-12 (exists) — independent of D1 | SAL-061 |
| D6 | **OD-04 line-discount approval details** | ADR-007 (approval engine) | SAL-022 |
| D7 | **OD-02 / ADR-017 PO partial-close event** | ADR-015 (PO events) | PRC-054, INB-006, INV-064 |
| D8 | **OD-03 / ADR-018 WAC late-reversal eligibility** | — (before A1 costing) | WAC-07, WAC-11 |
| D9 | **OD-07 / ADR-020 GR decrements incoming same TXN** | — | INV-065 |

## 3. The Sales → Reservation → Fulfillment → Dispatch → Shipping → Invoice chain

```
D-14 (reservation)            [D1]
   └─ SAL-041 reserve at confirm
        └─ Fulfillment module  [D2]  (pick unpicked→picked-reserved)
             └─ Dispatch FUL-030…032 [D3]  consumes reservation (INV-026)
                  └─ Shipping SHP-010…032 [D3]
                       └─ CustomerInvoice FIN-020 [D4]  (per dispatch; ADR-013 billable)
                            └─ PRC-055 invoiced qty++ (ADR-016) [D4]
```
Credit reservation (SAL-060, MOD-12) is **already implemented** and is *not* on this
chain — it gates confirm independently. Credit **override** (SAL-061) is a side branch
(OD-05) that needs only MOD-12.

## 4. B3 Reporting — NOT owner-blocked

RPT-001…004/010/020 are **P1B** and fully specified (read models, branch scope,
filters, CSV, ops dashboard with FIN-037 gen-failure counts, exec dashboard, stock
value). There is **no unresolved business decision**. B3 is a **future milestone**
sequenced after B1/B2 produce the operational data (invoices, shipments, payments).
It is blocked by *prerequisite data*, not by an owner decision. Do not label it
owner-blocked.

## 5. Recommended implementation order after approval

1. **Approve the 6 independent ADRs (014, 013, 015, 011, 007, 016)** → clears A1/A2 gates
   (INV-041, BRN-020…023, PRC-003, INB-004/005, SEC-40) with no chain dependency.
   **ADR-016 is independent but dormant:** its mechanism (dormant `InvoicedQty` column +
   Finance increments at B2) can be approved now, but it has **no immediate P1 impact** —
   PRC-055 only completes at B2 after FIN-020. Approving it now removes a future gate; it
   does not unlock anything today. (Correction 2026-12-07: §1 listed 016 as independent #6
   but this step previously said "5 independent" and omitted it — 016 IS independently
   approvable; it is simply dormant until B2.)
2. **Approve D-14 §14** → implement SAL-041 reservation at confirm; then the
   Fulfillment module (D2), Dispatch (D3), Shipping (D3).
3. **FIN-020 brief (D4)** → CustomerInvoice; PRC-055 counter activates (ADR-016).
4. **OD-05 (D5)** → SAL-061 override (independent, can run parallel to D1).
5. **OD-04 (D6), OD-02 (D7), OD-03 (D8), OD-07 (D9)** → remaining P1 tails.
6. **B3 Reporting** last (P1B, needs B1/B2 data).

## 6. What is already done (do not re-litigate)

Implemented-but-unapproved (D-14 draft, Sales Confirm credit path) and Complete items
are tracked in `docs/OWNER-DECISIONS-REVIEW.md`. OUT-01…07 and SEC-12 were corrected
to Complete on 2026-12-06. IDEM-06 flakiness was fixed. None of that needs a decision.