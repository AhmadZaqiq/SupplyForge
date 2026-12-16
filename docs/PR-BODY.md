# Finance AR + Shipping + Fulfillment slices (FIN-020/025, SHIP-1, FIN-HTTP)

> Prepared 2026-12-16. `gh` is not installed/authenticated on the agent
> machine, so this body was committed instead of opening the PR directly.
> Compare URL: https://github.com/AhmadZaqiq/SupplyForge/compare/main...fix/d14-inert-by-default
> CI status for the head commit could **not** be verified from the agent
> machine — check GitHub Actions before merging. Do not merge blind.

## Summary

70 commits, linear fast-forward from `main` (`4161e1f`): `main` →
`fix/plt-032-failclosed` (+4) → `fix/d14-inert-by-default` (+64 more).
`git merge-tree` dry runs for both steps: clean, no conflicts
(`docs/MERGE-READINESS.md`).

### Slices included

- **PLT-032 fail-closed** (on plt branch): self-approval bypass fix,
  fail-closed on missing cost; Inventory CI fixes.
- **B1/B2 Finance** (on plt): invoice generation, reconciliation,
  supplier invoices/lines/matching, AP credit notes, supplier payments,
  credit exposure, AR payment record/reverse core.
- **SHIP-1 Shipping** (INC1–INC4): shipment lifecycle, tracking events,
  delivery confirm/failure, carrier mappings, overdue sweep; 15 HTTP
  endpoints (`/api/v1/shipping`), CompanyAdministrator-only (TD-11).
- **FIN-020 CustomerInvoice** (INC1–INC4): schema, dispatch snapshot
  capture, invoice generation from snapshot (D8 remainder absorption),
  payment allocation (FIN-CALC-14/15), exposure conversion.
- **FIN-025 AR credit notes** (INC1–INC2): schema + service
  (create/apply/void; FIN-CALC-13 cap; Paid-flip amendment; void-after-
  Paid blocked per Register 2026-12-15).
- **FIN-HTTP (B-12 Option B)**: AR HTTP layer `/api/v1/finance` —
  invoice reads, payment record/allocate/reverse, credit-note
  create/apply/void/get/list; CompanyAdministrator-only; Idempotency-Key
  mandatory on POSTs; new read codes `finance.customerinvoice.read`,
  `finance.customercreditnote.read` (Register 2026-12-15).
- **CI gap closed (2026-12-16)**: Fulfillment.IntegrationTests step added
  — CI now runs all 18 test projects sequentially like
  `scripts/test-all.sh`; FIN-014 clarified AP-side (AR re-tagged FIN-030).

### Tests

- Full local gate (`scripts/test-all.sh`, single invocation): **1367/1367,
  18 projects, EXIT=0** — verified repeatedly, most recently after the
  2026-12-16 dev-DB migration apply. `dotnet format --verify-no-changes`
  exit 0.
- CI (`.github/workflows/ci.yml`): build + format verify + Host image +
  SQL container + all 18 projects sequentially. **Status for this head:
  unverified from agent machine (no gh)** — confirm green on GitHub.

### Migrations

All 49 migrations (10 contexts) applied to the **dev DB only** on
2026-12-16 after a verified backup
(`~/backups/SupplyForge-pre-migration-20261216.bak`, COMPRESSION +
CHECKSUM, RESTORE VERIFYONLY valid). This PR contains no new migrations.
Prod/other environments: apply per `docs/MIGRATION-APPLY-READINESS.md`
order after backup. Rollback = backup restore (never EF Down on populated DBs).

### Decisions / risks

- B-12 Option B: Finance HTTP is CompanyAdministrator-only; widening
  needs a separate decision.
- FIN-014 is AP-side per PRD; AR reversal attached to FIN-030
  (Register 2026-12-16).
- ADR-017…019 remain Proposed — nothing in this PR depends on them.
- Known flake (2026-12-14): one Inventory integration teardown timeout in
  a single gate run; passes on rerun.

### Open items

- Confirm GitHub Actions green for head commit before merging.
- Owner review of SHIP-1 agent defaults (CompanyAdmin-only permissions,
  Idempotency-Key on POSTs except overdue sweep,
  Delivered-only-with-proof, 7-day SHP-023 window).
- B3 Reporting not included (separate slice).
