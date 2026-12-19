# NEXT-SLICE-PROPOSAL-2 — planning only (no code)

**HISTORICAL** — prepared 2026-12-15 on branch `fix/d14-inert-by-default` @ `e98aeaf`. The state it describes is stale: FIN-025 INC1+INC2 complete, FIN-HTTP INC1–INC3 complete (B-12 AR done), all 49 migrations applied to dev DB 2026-12-16. This document is preserved as reference only; see `docs/HANDOFF.md` §2 for current state.

Prepared 2026-12-15 on branch `fix/d14-inert-by-default` @ `e98aeaf`
(= `origin/fix/d14-inert-by-default`, clean tree before this file).
FIN-020 service layer closed: INC1 `5e12d1b`/`bfb4beb`, INC2 `29fbb39`/`03e8f5c`,
INC3 `f7bae03`/`c0a81d3`, INC4 `ae60f02`/`e98aeaf`. Suite 1281/1281.
**No implementation is approved by this document. Wait for owner approval.**

## How this was verified (files read)

- `docs/HANDOFF.md` §2 (post-INC4 refresh in this step), `git log/status`.
- PRD: `docs/prd/INDEX.md` route via `05-09-finance-FIN.md` (FIN-020…030,
  FIN-025 P1B), `06c` §6.6.5 (FIN-CALC-13/14/15 caps), `05-11-reporting-RPT.md`
  (RPT-001…006/010/020 P1B), `05-03-inventory-INV.md` (INV-011 P1A).
- Matrix/progress: `docs/OWNER-DECISIONS-REVIEW.md` §4 FIN/RPT/INV rows + §7,
  `docs/B1-PROGRESS.md` §4–5, `docs/B2-PROGRESS.md` FIN-045…052 (all updated
  in this step to the real service-level state).
- Source spot-checks: `StockReconciliationService.cs` + Host worker exist;
  `.github/workflows/ci.yml` format step; `CustomerPaymentService.AllocateAsync`
  (audit-only, no outbox event); `InvoiceGenerationService` `InvoiceIssued` outbox (INC3).

## State in one paragraph

FIN-020…023, 026–030 are **done at service level** (no HTTP). HTTP for Finance
is blocked by **B-12** (permission-matrix owner decision). **FIN-025** (AR
credit notes) is deferred (D9 reserved its open-balance term at 0). Nine
approval-tracked migrations are file-only, not applied to the dev DB.

## Candidate evaluation

| Candidate | Blocker | Size | Risk |
|---|---|---|---|
| **A. FIN-025 AR credit notes** (P1B) | None structural — `CustomerInvoice` exists; needs owner decisions below (status/exposure semantics) + file-only migration approval | M (3 increments) | Medium — money semantics; wrong cap/status effect corrupts AR |
| **B. Pre-apply migration check** (9 pending) | None for the check (read-only); **applying** needs separate owner approval (AGENTS.md) | S (read-only report) | Low for check; medium for apply (legacy `Succeeded` rows vs CHECK, NOT NULL adds) |
| **C. B3 Reporting prerequisites** (RPT-001…006/010/020 P1B) | New Reporting module needs owner approval (FULFILL-1 precedent); payment-allocation outbox event does not exist yet (audit only) | L | Medium — new module + event contracts; MOD-6 event-only |
| **D. INV-011 reconciliation job** | **Already done** — `StockReconciliationService` + hourly Host worker (matrix INV-011 Complete) | — | — |
| **E. CI format step** | **Already done** — `ci.yml` "Verify formatting" (NFR-042) since before FIN-020 | — | — |
| **F. B-12 permission matrices** (Finance/Inbound HTTP) | The owner decision itself (OD/B-12 open) — unblocks all remaining HTTP | M–L once approved | Medium — auth surface; must not be agent-invented |

## Recommendation: Slice FIN-025 — AR credit notes (service level, no HTTP)

Rationale: FIN-025 is the only P1B Finance requirement whose dependency
(FIN-020) just landed and whose money term is already reserved in code (D9).
It completes the AR money loop (invoice → pay/credit) at the same
service-level depth as INC1–INC4. B3 and B-12 are bigger and need decisions
first; the migration check (B) is a half-day read-only task that can run
anytime and is not a slice.

Increments (each independently verifiable; commits only on approval):

1. **INC1 — schema:** `CustomerCreditNote` (+lines if PRD needs) mirroring AP
   `CreditNoteService` shapes; EF mapping; ONE file-only Finance migration
   (not applied); domain tests (FIN-CALC-13 cap ≤ original total, cumulative).
2. **INC2 — service:** create/apply/void with reason, branch+permission
   pattern of record/allocate; apply reduces open balance (activates the D9
   term in FIN-CALC-14) and `OutstandingInvoices`; void reverses; audited,
   idempotent. Tests in plan names before code runs.
3. **INC3 — verification + docs:** targeted FIN-025 tests (unit+integration),
   Architecture, migrations-from-scratch, full `test-all.sh` single run,
   matrix/progress/HANDOFF updates. No HTTP (B-12 unchanged).

Excluded: HTTP endpoints (B-12), FIN-024 PDF/email (P2), applying migrations.

## Owner decisions needed (one line each, with recommendation)

1. **Approve FIN-025 slice (INC1–INC3 above) + one file-only Finance migration** — recommend **approve**.
2. **Credit note against a Paid invoice** — recommend **allow** (cumulative ≤ original total per FIN-CALC-13; status unchanged, Paid stays Paid; excess rejected whole, mirroring INC4).
3. **Exposure effect of applying a credit note** — recommend **decrement `OutstandingInvoices` by applied amount** (same TXN, mirroring INC4 allocation).
4. **Status effect on PartiallyPaid invoices** — recommend **none** (forward-only FIN-022; credit tracked on the note/open-balance, status never moves backward).
5. **Apply the 9 pending file-only migrations to the dev DB** — recommend **run read-only pre-apply check first; defer apply** to a planned window (separate approval).
6. **Unblock B-12 for Finance HTTP (permission matrix)** — recommend **defer until FIN-025 closes**, then decide matrix in one review.
7. **Approve B3 Reporting module creation** — recommend **defer** until FIN-025 done; decide event-contract scope (incl. new payment-allocated event) then.
