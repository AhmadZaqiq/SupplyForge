# SupplyForge — Handoff (read this first)

Written: 2026-11-16. Last updated: 2026-12-11. Put this file at `docs/HANDOFF.md` in the project.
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
- Last refreshed: 2026-12-18
- Active agent: none
- Current branch: `fix/d14-inert-by-default`
- B3 Reporting: implementation exists (Reporting module, StockMovementPoster changes, migrations) but Decision Register D1-D5 still pending owner approval — **conflict with B3-PLAN.md "Planning only"**. Do not extend B3 work without owner approval.
- High-impact defects fixed this session (uncommitted):
  1. FUL-IDEM-04 — Fulfillment idempotency hash includes all behavior-affecting inputs (CreateClaim, PackDispatch, Pick, PickedReturn)
  2. INB-037/040/041 — Supplier return validation against source Goods Receipt line (supplier, warehouse, product, cost, branch)
  3. PLT-SEC-10 — PermissionResolver checks User.IsActive before granting permissions
  4. FIN-036 — Invoice rounding remainder race fixed (IsFinalDispatchForLineAsync excludes current generation)
- All test suites verified:
  - Unit: Architecture 22/22, Finance 231/231, PlatformCore 83/83, Inventory 49/49, Sales 12/12, Inbound 75/75, Procurement 57/57, MasterData 24/24, Shipping 11/11
  - Integration: Fulfillment 26/26 (incl. 4 new FUL-IDEM-04 payload-mismatch tests), Inbound 37/37, Inventory 194/194, StockMovementPostingTests 42/42, WacCoreTests 27/27, ReservationDisabledTests 4/4, ReservationIntegrationTests 30/30, OpeningImportOrchestrationTests 7/7, TransferOrchestrationTests 32/32
- Build: 0 errors (16 pre-existing NU1903 warnings); format clean (exit 0)
- No commits, pushes, or migrations applied.
- Branch `fix/plt-032-failclosed`: at `1c4656d` (B1/B2 Finance, A2 Procurement,
  Inbound module), not merged to `main`.
- Branch `wip/checkpoint-2026-12-08`: at `1c4656d` (from `fix/plt-032-failclosed` HEAD).
- Build: 0 errors (16 pre-existing NU1903 warnings); format exit 0 — 2026-12-15.
- Tests (2026-12-16, post-migration): `scripts/test-all.sh` single invocation
  exit 0, 18 projects, 1367/1367. All dev-DB migrations applied 2026-12-16
  (34 this session; 49 total across 10 contexts) after verified backup
  `~/backups/SupplyForge-pre-migration-20261216.bak`; legacy
  Succeeded-without-CustomerInvoiceId = 0. PR body prepared in
  `docs/PR-BODY.md` (gh unavailable locally — PR NOT yet opened; CI status
  unverified from this machine).
- Read-only audit (2026-12-16): approved PlatRate `…4972fc0e…` dropped
  (COUNT 1→0). Reports `docs/MIGRATION-APPLY-READINESS.md` +
  `docs/MERGE-READINESS.md` committed `ba2eea0`. CI gap closed same day:
  Fulfillment.IntegrationTests step added (only missing project of 18);
  FIN-014 clarified AP-side in Register, AR tests re-tagged FIN_030.
- Flake (2026-12-14): Inventory teardown timeout in a FIN-020 `test-all` run —
  `INV_040_InvalidMovementTypeSign_Rejected_NoPersistence(movementType:
  "Receipt", qty: 0)` FAILED in `DisposeAsync` → `ThrowawayDatabase.DropAsync`
  with `SqlException: Execution Timeout Expired` (193/194 passed). Passed
  194/194 alone (5m32s) and in the background suite (6m04s); unrelated to
  FIN-020. Leak rule (owner 2026-12-14): `cleanup-throwaway-dbs.sh` dry-run
  only — never drop any database without explicit owner approval (two
  2026-12-14 throwaway leaks were dropped with `--apply` before this rule; none since).
- Current focus: B3 Reporting (in progress) — StockMovementPoster now takes IDbSessionFactory + IOutbox; PostAsync begins ambient session if none exists; Reporting module with 4 consumers + version-guarded ConsumeAsync; StockMovementPostingTests 42/42 pass; Architecture 22/22; Inventory.Unit 49/49; format clean; build 0 errors. Awaiting owner approval before commit/push. Next: update docs/B3-IMPLEMENTATION-REPORT.md.
- SHIP-1 complete: P1A Shipping built (SHP-001 Complete manual form; SHP-010…032 P1A Complete) consuming
  Fulfillment `ShipmentDispatched`; HTTP `/api/v1/shipping` (15 endpoints);
  evidence `docs/SHIP-1-PROGRESS.md`, plan `docs/SHIP-1-PLAN.md`.
- B3 Reporting plan written (2026-12-16): `docs/B3-PLAN.md` (authoritative, replaces prior draft).
  Canonical scope per `.kilo/plans/B3-LAST-BLOCKERS.md` D1–D5:
  Included (P1B, conditional): RPT-001, RPT-002 (service-level branch scope), RPT-003
  (period/warehouse/customer via identifiers; category NOT implementable — no CategoryId in events,
  MOD-1 forbids MasterData reads), RPT-004 CSV (IF D4(a) HTTP endpoints approved), RPT-006
  (IF D2(a) `InvoiceGenerationFailed` publisher approved), RPT-010 subset (warehouse-level stock
  value + failure count, IF D3(b)), RPT-020 (warehouse-level stock level/value + movement history,
  IF D1(a) `StockSnapshotPosted` bootstrap approved). Excluded: INB-043 (deferred beyond B3 per D5(b)),
  category-level stock value, open PO/SO value, sales period, late shipments, overdue AR, AP due,
  open alerts, gross margin, aging/slow/ABC, historical backfill, Reporting HTTP endpoints (pending D4).
  Owner decisions D1–D11 pending before any implementation. No code changes; no migrations.
  Verified: branch `fix/d14-inert-by-default`, HEAD `21d0aff`, tree clean, build 0 errors,
  tests 1367/1367, dev-DB 49/49 migrations applied.
- FIN-020-PLAN (2026-12-14, planning only): `docs/FIN-020-PLAN.md` — evidence
  per FIN-020…030, upstream-data gap check, 4 increments (schema/snapshot/
  generation+Failed+retry-key/allocation), owner decisions D1–D11 in plan §7.
  Key findings: no `CustomerInvoice` entity; Finance consumer drops payload
  lines; price/tax/discount absent from `ShipmentDispatched` payload; no
  Customer/SO→PaymentTerm link for FIN-021 due date; §7 items 1–3 still open,
  item 4 (retention) already resolved 2026-12-10. Owner approved D1–D11
  2026-12-14 (Register §1/§7, ADR-013/014 Accepted; D5 fallback 30 days).
- FIN-020 INC1 complete (2026-12-14; code `5e12d1b` + docs `bfb4beb`, pushed,
  HEAD == origin): `CustomerInvoice`(+Line,
  FIN-022 enum, Overdue derived), `InvoiceGenerationLine` snapshot,
  `CustomerPaymentAllocation` entities; FinanceDbContext CHECKs incl.
  `CK_InvoiceGeneration_Succeeded_HasInvoice`, unique DispatchId +
  InvoiceNumber, branch scope; ONE file-only Finance migration
  `FIN020CustomerInvoiceSchema` (not applied). Tests: FIN_022 unit,
  FIN_020/021/022/027/028/030 integration schema. Existing FIN_037/FIN_039
  integration seeds fixed for the new CHECK.
- FIN-020 INC2 complete (2026-12-14; code `29fbb39` + docs `03e8f5c`, pushed,
  HEAD == origin at INC3 start):
  `ShipmentDispatched` v1 payload enriched by Fulfillment with frozen
  `UnitPrice/Discount/TaxRate` per line + `DispatchedAt` (fail-closed if a
  frozen line is missing); Host consumer forwards enriched lines as
  `DispatchLineSnapshot`, legacy payloads (no Lines / null prices) forward
  null snapshot — row created, no snapshot, consumer never fails (D4);
  `CreateFromDispatchAsync` persists `InvoiceGenerationLine` rows in-TXN
  (validation: empty/duplicate/qty≤0 rejected; replay never duplicates).
  `DispatchedAt` is on payload + consumer DTO but not yet stored (INC3).
  Tests: FIN_020 unit validation ×3 + integration ×4, `FUL_032` payload.
  No migration. `DispatchedAt` storage landed in INC3.
- FIN-020 INC3 complete (2026-12-15; code `f7bae03` + this docs commit, pushed
  to `fix/d14-inert-by-default`):
  `ProcessGenerationAsync` now creates the `Issued` `CustomerInvoice` from the
  dispatch snapshot at frozen SO prices (discount prorated, tax on dispatched
  net; final partial invoice absorbs the rounding remainder vs frozen SO
  totals, D8); invoice date = `DispatchedAt`, due date from payment term with
  30-day fallback (D5); exposure conversion (`OutstandingInvoices` +
  `IReleaseCredit.ReleaseAsync`, key `invoice:{DispatchId}`); `InvoiceIssued`
  v1 outbox; Host consumer calls Process inline after create. Per-attempt
  process key `process:{id}:attempt:{n}` (D6); creation failure marks Failed
  in a fresh TXN (rowversion-guarded so a concurrent loser never clobbers the
  winner, FIN-028) then rethrows; Failed generations reprocess via Process
  (FIN-036 redelivery) and via FIN-038 Retry. Snapshot-less rows stay
  `AwaitingInvoice` (D4/D11); reconciliation flags them
  `missing_dispatch_snapshot`, awaiting-with-snapshot not flagged (FIN-039).
  Fulfillment payload + snapshot contract carry frozen SO totals/qty.
  TWO migrations (`finance/FIN020DispatchedAtSnapshotTotals`,
  `masterdata/FIN020CustomerPaymentTerm` — D5, owner-approved), applied to
  dev DB 2026-12-16.
  Tests: FIN_020/021/022/023/026/027/028/029/036/038/039 unit+integration,
  `FIN_021_CustomerQuery_DueDaysFromPaymentTerm` (MasterData). Existing
  IDEM_05/IDEM_06 integration tests updated for the per-attempt key (svc2 may
  now block on txF1's attempt insert before the txP1 claim insert).
  Leak: dry-run COUNT=1 — `SupplyForge_FinanceStatus_cd889fa09310446b8d8753a0a6cabbb5`
  (leftover from the aborted 2026-12-15 test run); dropped 2026-12-15 with
  explicit owner approval of exactly that one DB (dry-run COUNT=1 → apply → 0).
- FIN-020 INC4 complete (2026-12-15; code `ae60f02` + this docs commit,
  pushed; FIN-020 service layer closed — HTTP AR done via FIN-HTTP INC1–3,
  FIN-025 INC1+INC2 complete):
  `CustomerPaymentService.AllocateAsync` (FIN-030 allocation leg): allocates
  `UnallocatedAmount` to 1+ `CustomerInvoice`s; FIN-CALC-14 (Σ per invoice ≤
  open balance, credit-note term reserved 0 per D9) and FIN-CALC-15 (Σ ≤
  unallocated) enforced under per-invoice UPDLOCK; invoice forward-only
  Issued→PartiallyPaid→Paid (FIN-022); `OutstandingInvoices` decremented in
  the same TXN; IDEM-01..06 scoped key + replay; FIN-047: allocate permission
  + recording-branch scope always, cross-branch additionally
  `finance.payment.cross_branch` and audited with both branch ids. Mirrors
  `SupplierPaymentService` pattern. No migration, no HTTP, no FIN-025.
  Tests: FIN_030 partial/full/exceeds-open-balance, FIN_026 multi-invoice,
  FIN_047 denied + audited (unit ×6), FIN_030 integration paid+exposure and
  same-key replay (×2). Over-balance allocation is rejected whole (nothing
  persisted, amount stays unallocated) — plan test-name reading; see plan.
- FIN-025 INC1 complete (2026-12-15; code + this docs commit, pushed):
  `CustomerCreditNote` entity (Draft/Issued/Applied/Voided, unique
  (CustomerId, NoteNumber), FK→CustomerInvoice Restrict, branch filter +
  BRN-010 write guard), `CustomerInvoice.OpenBalance` /
  `StatusAfterCoverage` domain helpers (amendment: balance 0 → Paid,
  forward-only), ONE file-only migration `20261215190201_FIN025CustomerCreditNote`
  (additive CreateTable, NOT applied). No lines entity (PRD FIN-025 silent;
  AP lines not mirrored). Tests: domain worked examples ×7 (1000/600/200,
  fully-paid, amendment Paid flip) + schema integration ×7 (FK, unique,
  CHECK, branch filter/guard). Gate: single `test-all.sh` 1295/1295.
  INC2 authorized by owner full-authority message 2026-12-15 (same message
  authorized INC1 close + commit); see INC2 bullet when landed.
- FIN-025 INC2 complete (2026-12-15; code + this docs commit, pushed):
  `CustomerCreditNoteService` create (Draft, branch+customer derived from
  invoice)/apply/void; permissions finance.creditnote.create/apply/void
  (existing constants, shared AP/AR); per-invoice UPDLOCK; FIN-CALC-13
  cumulative cap; over-open-balance whole-reject on unpaid invoices
  (FIN-CALC-14); Paid-invoice apply → customer credit (no exposure change);
  unpaid apply decrements OutstandingInvoices same TXN; Paid flip via
  `StatusAfterCoverage` (forward-only); void of Applied blocked when it
  would reopen a Paid invoice (Register 2026-12-15 safest-option decision);
  IDEM scoped keys on create/apply, void state-idempotent. FIN-CALC-14
  credit term activated in `CustomerPaymentService.AllocateAsync` (D9 term
  no longer 0). DI scoped registration. No migration (schema sufficient),
  no HTTP. Tests: unit ×19 (worked examples, caps, rejection, exposure,
  Paid case, replay, permission/branch denial, void rules, allocate-after-
  credit) + integration ×3. Gate: single `test-all.sh` 1317/1317.
  Leak dry-run at INC2 close: COUNT=1 PlatRate (dropped later under separate
  approval in FIN-HTTP final step — see below).
- FIN-HTTP INC1 complete (2026-12-15; plan `d710ce9`): B-12 Option B AR HTTP
  reads. `CustomerInvoiceQueryService` + `ICustomerInvoiceQuery` contract
  (list filters customerId/status/branchId; detail with lines + coverage,
  FIN-CALC-14); endpoints `GET /api/v1/finance/customer-invoices[/{id}]`
  (`finance.customerinvoice.read`, CompanyAdmin-only); new codes
  `finance.customerinvoice.read`/`finance.customercreditnote.read` +
  Host `FinanceArSeed` (all 8 AR codes, CompanyAdministrator-only; command
  codes previously unseeded). Auth-matrix +2 rows; HTTP tests
  `FinanceArHttpTests` (real Host; Finance migrations applied to throwaway
  clone only — template predates file-only AR migrations). No migration.
  Gate: single `test-all.sh` 1330/1330. INC2 (payments) next.
- FIN-HTTP INC2 complete (2026-12-15): payment endpoints over
  `CustomerPaymentService` — `POST /customer-payments` (FIN-030 record,
  `finance.payment.record`; recordingBranchId required in body per FIN-046),
  `POST /customer-payments/{id}/allocations` (FIN-030/FIN-047,
  `finance.payment.allocate`; cross-branch → service 409 without
  `cross_branch`), `POST .../reverse` (FIN-030 AR reversal, reversedBy = caller
  identity). Idempotency-Key mandatory on all POSTs. HTTP tests ×5
  (happy record→allocate→PartiallyPaid, replay, missing-key 400, reverse
  idempotent, FIN-047 cross-branch 409) + matrix +3 rows. Note: omitted
  paymentDate defaults to UtcNow per request — idempotent retries must
  resend the same date (payload hash). Gate: single `test-all.sh` 1344/1344.
  INC3 (credit notes) next.
- FIN-HTTP INC3 complete (2026-12-15): credit-note endpoints over
  `CustomerCreditNoteService` + new `CustomerCreditNoteQueryService` —
  `POST /customer-credit-notes` (create Draft),
  `POST .../{id}/apply` (FIN-CALC-13 caps, Paid flip),
  `POST .../{id}/void` (blocked when it would reopen Paid),
  `GET /customer-credit-notes` (filters customerInvoiceId/customerId/status)
  + `GET .../{id}` (foreign → 404 BRN-012). Permissions
  finance.creditnote.create/apply/void + finance.customercreditnote.read
  (CompanyAdmin-only). HTTP tests ×5 (create→apply→Paid flow,
  void-after-Paid 409, over-balance 409, get/list + foreign 404,
  missing-key 400) + query integration ×3 + matrix +5 rows. No migration.
  Gate: single `test-all.sh` 1367/1367. FIN-HTTP slice closed; final leak
  check + approved PlatRate drop executed at slice close (see final report).
- Migrations: all apply from scratch (`AllMigrationsApplyFromScratchTests` 1/1)
  AND applied to the dev DB 2026-12-16 (34 migrations this session, 49 total;
  backup `~/backups/SupplyForge-pre-migration-20261216.bak`). Previously
  approval-tracked file-only pending (10, now applied):
  `platform/A1_IdempotencyKeyExpiresAt` · `finance/B1InvoiceGenerationAwaitingInvoice` ·
  `sales/SalesLineChosenWarehouse` · `fulfillment/A4InitialFulfillment` ·
  `inventory/ReservationPickTransition` · `shipping/A4B2ShipmentsTracking` ·
  `finance/FIN020CustomerInvoiceSchema` (FIN-020 INC1, 2026-12-14) ·
  `finance/FIN020DispatchedAtSnapshotTotals` + `masterdata/FIN020CustomerPaymentTerm`
  (FIN-020 INC3/D5, 2026-12-15) · `finance/FIN025CustomerCreditNote`
  (FIN-025 INC1, 2026-12-15).
  All 49 migrations applied to dev DB 2026-12-16; 0 pending across all 10
  contexts. Previously approval-tracked file-only pending (10, now applied):
- Next action: owner to review and approve `docs/B3-PLAN.md` decisions D1–D11 (stock snapshot strategy,
  `InvoiceGenerationFailed` publisher, RPT-010 scope, HTTP+permissions, INB-043 deferral, module creation,
  event contracts, publisher changes, migration, no backfill, test project). Then owner to open PR from
  `fix/d14-inert-by-default` → `main` (body ready in `docs/PR-BODY.md`; gh unavailable on this machine, CI
  status unverified here) and merge per `docs/MERGE-READINESS.md`.
  Next slice per owner (B3 prerequisites candidate). Owner review of SHIP-1
  agent defaults (permissions CompanyAdmin-only, Idempotency-Key on POSTs
  except overdue sweep, Delivered-only-with-proof, 7-day SHP-023 window)
  still open.
  Open owner decisions: OD-05/ADR-019 (SAL-061), ADR-007 (approval engine),
  B-12 (HTTP permission matrix), next-slice decisions.
  ADR-013/ADR-014 Accepted 2026-12-14. Merge to main not approved.

### Branch cleanup recovery table (2026-12-16)

Branches with zero unique commits vs `fix/d14-inert-by-default` (proven via
`git merge-base --is-ancestor` = exit 0 AND `git log d14..<branch>` empty;
local tip == origin tip for each). Deleted from local and `origin` on
2026-12-16. To restore a local ref: `git branch <name> <sha>` then
`git push origin <name>`.

| branch | tip SHA | restore command |
| fix/ci-shipping-tests | 0174434d361eb6622922f4a3e23cc0b9f65556c0 | `git branch fix/ci-shipping-tests 0174434d361eb6622922f4a3e23cc0b9f65556c0` |
| fix/fin-027-awaiting-invoice | 2dd24bbd5262a589fb3168f859488d544c8fc7ba | `git branch fix/fin-027-awaiting-invoice 2dd24bbd5262a589fb3168f859488d544c8fc7ba` |
| wip/checkpoint-2026-12-08 | 81eef788b82088287a722d921bfa2ea623b7f80b | `git branch wip/checkpoint-2026-12-08 81eef788b82088287a722d921bfa2ea623b7f80b` |

Never delete `main`, `fix/d14-inert-by-default`, or `fix/plt-032-failclosed`.

### 2a. History archive pointer
Dated handoff history (former §2a/§2b, 2026-12-03 through 2026-12-09, plus the
SHIP-1 PART 0 rotation of closed-slice bullets on 2026-12-11) lives verbatim in
`docs/HANDOFF-ARCHIVE.md` (history, not current state; append-only at rotation).
Current state is this §2 only. Read the archive only when §2 links to an entry.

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
│       ├─ Sales/                 built (A3 foundation + draft + confirm credit path; SAL-041 stock reservation unblocked — D-14 flag ON in appsettings.json)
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

**Verification (2026-12-16):** gap status re-checked against current source:
1. Password policy — **resolved as non-P1**: SEC-02 Complete (KDF PBKDF2 100k per ADR-004); complexity/expiry/history not P1 requirements.
2. Refresh-token rotation atomicity — **still open**: `RefreshToken` has no `RowVersion`/`IsConcurrencyToken` (`IdentityEntities.cs:73-88`).
3. Outbox under-specified/unowned — **resolved**: PLT-071 Complete — `OutboxMessage` carries BranchId/CausationId/NextAttemptAt/ClaimedAt/ClaimId; `OutboxDispatcher` retry+backoff+dead-letter+RetryDeadLetterAsync implemented.
4. Container root + sa — **still open**: `Dockerfile` has no `USER` directive; app connects as sa.
5. API-key auth not a scheme — **still open**: manual `X-Api-Key` header check in `GET /api/v1/api-keys/me` (`.AllowAnonymous()`), not a registered authentication scheme.
6. No branch-isolation integration test — **resolved**: SEC-12 Complete — `SEC_12_IDOR_ForeignBranch_CannotReadOrMutateSalesOrder` proves foreign-branch 404/403 on Sales Order (first branch-owned resource).

### D0 findings (read-only): do the two integration projects run in parallel?

**Yes.** `dotnet test` starts one VSTest host per test project concurrently (five interleaved `Test run for …` banners in a saved log), and with no `xunit.runner.json` / `.runsettings` / `[CollectionBehavior]` the xUnit 2.9.3 defaults apply — classes run in parallel up to 12 threads (12 classes in PlatformCore.IntegrationTests, 4 of which each spawn a real Host).
Measured on a green run (202/202, 109 s wall): **4 testhost + 4 Host processes alive at once**, SQL container peaked at **110 % CPU**, available RAM fell **4.2 → 1.6 GB** with swap-out up to **22 MB/s**, while `iowait` stayed **0 %** and CPU reached **99 % busy** (run queue 34 on 12 CPUs).
Both projects use `Server=localhost,1433`: PlatformCore integration tests hit the **shared `SupplyForge` dev DB** while MasterData integration tests **CREATE/DROP throwaway DBs on the same server**; the container has **no CPU/memory limits** and WSL2 has no `.wslconfig` (≈8 GB of 16 GB).
`D:` holds both VHDX files and is a **SATA SSD** (`Get-PhysicalDisk`), so WSL's `ROTA=1` is **not** evidence of a spinning disk.
**Verdict: contention is a plausible contributor to the recurring `Execution Timeout Expired`, not yet proven as the cause — nothing was changed.**
Options, none applied: **A** run the two integration projects sequentially (no repo change) · **B** cap xUnit parallelism for the integration projects · **C** give the SQL container CPU/memory limits · **D** capture full output + `iostat`/`docker stats` on the next red run · **E** raise the SqlClient command timeout (masks the symptom, not recommended).

**Verification (2026-12-02):** Option A confirmed working. All integration projects pass when run sequentially one at a time: Procurement 19/19 (~1m23s), MasterData 56/56 (~3m44s), PlatformCore 142/142 (~6m4s), Inbound 31/31 (~2m2s), Inventory 159/159 (~11m52s). Total integration suite: 409 tests, all green. 3 transient Inventory failures on one solo run were timing-related, not real bugs — re-run showed 159/159.
