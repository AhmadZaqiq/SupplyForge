# B1 Progress — SupplyForge Invoice Generation

Slice: **B1 Invoice generation** (PRD §11.2). Created: 2026-12-02.
Authority: PRD v0.8 + accepted ADR-001…006, 008, 009. This file tracks increment
status only; it is not a requirements source.
**Active agent:** none · **Last handoff:** 2026-12-02T23:00:00Z

---

## 0. Blocked on the owner (not implemented, not guessed)

Per PRD §0 rule 3 and project `AGENTS.md` ("do not invent the mechanism"), these
are **documented, not implemented**. Unrelated B1 work continues where possible.

| # | Requirement | Blocker | Evidence | Options | Consequence of each option |
|---|---|---|---|---|---|
| B1 | **HTTP endpoints** (all Finance controllers) | **B-12** permission matrix owner decision deferred | PRD `11` B1 row; `04a` MOD-1 | (a) Owner approves B-12 → implement endpoints. (b) Defer → domain services only, no HTTP API. | (a) complete B1 API surface. (b) B1 incomplete (no HTTP API). |
| B2 | **FIN-036** Outbox consumer + background job retry | **OUT-03/OUT-07** — no outbox dispatcher owner | PRD `05-09` FIN-036; `04c` OUT-03/07 | (a) Owner assigns dispatcher → implement retry job. (b) Defer → manual retry only (FIN-038). | (a) automatic failed-generation retry. (b) failed generations need manual retry. |

---

## 1. Completed work

### B1-1: Finance module foundation
- **Finance.Contracts** project: marker + `ICreditExposureQuery`, `IReserveCredit`, `IReleaseCredit` interfaces; `PermissionCodes.FinanceInvoiceSkip`, `FinanceInvoiceGenerate`
- **Finance.Domain** project: marker + `InvoiceGeneration` entity + `InvoiceGenerationAttempt` entity; `InvoiceGenerationStatus` enum; `SupplierInvoice` entity + `SupplierInvoiceLine` entity; `SupplierInvoiceStatus` enum; `ReconciliationReport` entity + `ReconciliationMismatch` entity
- **Finance.Infrastructure** project: `FinanceDbContext` (finance schema, `InvoiceGeneration`/`InvoiceGenerationAttempt`/`SupplierInvoice`/`SupplierInvoiceLine`/`ReconciliationReport`/`ReconciliationMismatch` DbSets, branch-scope global query filter + write-scope enforcement BRN-010/Q-E, check constraints), `IDbSessionFactory`, `FinanceDbContextFactory`, migrations `20261202174242_B1B1InitialFinance` + `20261202215423_B1B2FinanceReconciliationReport` + `B2B1FinanceSupplierInvoices` (file-only)
- **InvoiceGenerationService**: `CreateFromDispatchAsync` (idempotent IDEM-01), `ProcessGenerationAsync` (state machine + outbox events), `SkipGenerationAsync` (`finance.invoice.skip` permission check FIN-029a), `RetryGenerationAsync` (`finance.invoice.generate` permission check FIN-038, idempotency IDEM-07); branch-guarded; audit write per operation; `SkipGenerationAsync` rejects `Succeeded` rows (source-state guard, FIN-029a); generation status is `AwaitingInvoice` (not `Succeeded`) until FIN-020 links a `CustomerInvoiceId` (updated 2026-12-15: FIN-020 INC3 creates the `CustomerInvoice` and links it; snapshot-less legacy rows stay `AwaitingInvoice` per D11).
- **ReconciliationJobService**: `RunAsync()` — runs reconciliation sweep, writes `ReconciliationReport` + `ReconciliationMismatch` rows to `finance` schema (FIN-039 job)
- **ReconciliationWorker** (Host.Integrations): `BackgroundService` wrapper — runs `ReconciliationJobService` on configurable interval (60 min default), sets system-wide branch scope for sweep duration
- **ServiceCollectionExtensions.cs** (Host): registered `FinanceDbContext`, `InvoiceGenerationService`, `ShipmentDispatchedConsumer`, `IDbSessionFactory`, `IInvoiceGenerationQuery`, `IInvoiceReconciliationQuery`, `ReconciliationJobService`; `AddHostedService<ReconciliationWorker>()`
- **Host.csproj**: added ProjectReference to Finance projects
- **PermissionCodes.cs**: added `FinanceInvoiceSkip`, `FinanceInvoiceGenerate`
- **SupplyForge.slnx**: added Finance projects
- **ShipmentDispatchedConsumer**: moved to `Host.Integrations`, subscribes to `ShipmentDispatched` integration event, triggers `CreateFromDispatchAsync`

### B1-2: Monitoring query (FIN-037)
- **IInvoiceGenerationQuery** + `InvoiceGenerationSummaryDto` contract
- **InvoiceGenerationQueryService**: lists Pending/Failed older than threshold or any Skipped generation; branch scope via DbContext global filter

### B1-3: Reconciliation job (FIN-039)
- **IInvoiceReconciliationQuery** + `ReconciliationReportDto`/`ReconciliationMismatchDto` contract
- **InvoiceReconciliationQueryService**: identifies Pending/Failed/NotStarted/Skipped-without-reason mismatches within a time window; branch scope via DbContext global filter
- **ReconciliationJobService**: writes `ReconciliationReport` + `ReconciliationMismatch` rows per sweep (job, not just query)
- **ReconciliationWorker**: `BackgroundService` that runs the job on a schedule

### B1-4: Permission checks (FIN-038, FIN-029a)
- `RetryGenerationAsync`: checks `finance.invoice.generate` permission before processing
- `SkipGenerationAsync`: checks `finance.invoice.skip` permission before processing
- `IPermissionResolver` injected into `InvoiceGenerationService` constructor

### B1-5: B2 start — Supplier invoice (FIN-001, FIN-002)
- **SupplierInvoice** entity: SupplierId, InvoiceNumber, InvoiceDate, DueDate, TaxAmount, TotalAmount, BranchId, Status (Draft/Matched/Mismatch/Approved/PartiallyPaid/Paid/Disputed/Cancelled), PoId, ReceiptId
- **SupplierInvoiceLine** entity: InvoiceId, ProductId, Qty, UnitPrice, Discount, Tax, LineTotal
- **Unique index** on (SupplierId, InvoiceNumber) — FIN-002
- **Check constraint** on valid statuses
- DbSets + branch-scope filter + write enforcement in FinanceDbContext
- Migration `B2B1FinanceSupplierInvoices` (file-only)

### B1-6: Tests
- **Unit tests**: 42 passing (Finance.UnitTests) — FIN-027/028/029a state machine + idempotency + branch guard; FIN-037 monitoring query (8 tests); FIN-038/FIN-029a permission checks (4 tests); FIN-039 reconciliation job (4 tests); FIN-001/002 SupplierInvoice entity (8 tests)
- **Integration tests**: SQL Server unavailable (no Docker) — integration tests written but not run. Previously verified: 11/11 Finance integration tests passed when SQL Server was available.

### Architecture test update
- **BranchScopeArchitectureTests**: added `FinanceDbContext.cs` exemption for direct scope flag access (same as ProcurementDbContext/MasterDataDbContext/InboundDbContext) — for global query filter + write-scope enforcement only

---

## 2. Verification evidence (2026-12-02)

| Check | Result |
|---|---|
| `dotnet build` | 0 errors, 0 warnings |
| `dotnet format SupplyForge.slnx --verify-no-changes` | exit 0 (clean) |
| Unit tests (307 total) | Finance 169/169, Procurement 57/57, Inbound 64/64, PlatformCore 75/75, Inventory 45/45, MasterData 24/24 — all passed |
| ArchitectureTests | 22/22 passed |
| Integration tests | Not run — SQL Server unavailable (no Docker daemon). Previously verified: 75/75 Finance, 19/19 Procurement, 56/56 MasterData, 142/142 PlatformCore, 32/32 Inbound, 159/159 Inventory |
| Migrations | File-only; no migration applied to shared dev DB. 3 Finance migrations: `20261202174242_B1B1InitialFinance`, `20261202215423_B1B2FinanceReconciliationReport`, `B2B1FinanceSupplierInvoices` |

**B1-CLOSEOUT re-verification (2026-12-09, measured this session; the table above is the
2026-12-02 historical record):** baseline on `99b57f1` — Finance.UnitTests 171/171,
Finance.IntegrationTests 75/75. After B1-CLOSEOUT — `dotnet build` 0 errors / 0 warnings (exit 0);
`dotnet format SupplyForge.slnx --verify-no-changes` exit 0; Finance.UnitTests **173/173**
(+2 FIN-027 tests), Finance.IntegrationTests **76/76** (+1 IDEM-05 test);
`AllMigrationsApplyFromScratchTests` 1/1 passed; `scripts/test-all.sh` **exit 0, 17 projects,
1043/1043 passed** (PlatformCore.IntegrationTests 154/154 — no timeout this run). No migration
was created or applied by B1-CLOSEOUT.

**B1-CLOSEOUT-2 re-verification (2026-12-10, measured this session; on top of `8e65629`):**
IDEM-06/07 retention restored for invoice Process/Retry via
`TryClaimOrReplayWithRetentionAsync` (7-day `DispatchToInvoiceRetention` kept on the
wait-and-replay path). Baseline at `8e65629` — Finance.UnitTests 173/173,
Finance.IntegrationTests 76/76. After B1-CLOSEOUT-2 — `dotnet build` 0/0 (exit 0);
format verify exit 0; Finance.UnitTests **173/173**, Finance.IntegrationTests **78/78**
(+2 IDEM-06 expiry tests; IDEM-05 DMV test green); PlatformCore retention tests
**10/10** (+2 replay-with-retention tests); `AllMigrationsApplyFromScratchTests` 1/1;
`scripts/test-all.sh` **exit 0, 17 projects, 1047/1047 passed** (two earlier full runs
flaked on leaked throwaway databases in `ThrowawayDatabase.CreateAsync`; 260 leaked
databases dropped, shared `SupplyForge` DB untouched, clean rerun passed). No migration
was created or applied. The retention item in `docs/OWNER-DECISIONS-REVIEW.md` §7 item 4
is resolved by this change (that file was outside B1-CLOSEOUT-2 diff scope; update it
on next touch).

---

## TEST-HYGIENE-1 addendum (2026-12-10)

Root cause of leaked throwaway databases (`SupplyForge_*`), measured 2026-12-10:

1. **xUnit `IAsyncLifetime` semantics**: if `InitializeAsync` throws, xUnit does
   not call `DisposeAsync`. 44 test classes created their database in
   `InitializeAsync` and dropped it only in `DisposeAsync`, so a failed
   setup leaked the database.
2. **Per-method classes**: MasterData (6) and PlatformCore (2) classes called
   `CreateAsync` outside any `try`, so a throw mid-test never reached `DropAsync`.
3. **Weak `DropAsync` copies**: 7 of 8 `ThrowawayDatabase.cs` copies lacked
   `SqlConnection.ClearAllPools()` before the drop (pooled connections can
   block `DROP DATABASE`) and lacked a `DB_ID` existence guard, retry, and logging.

Fix (test-only, no production code):

- Identical canonical core in all 8 `ThrowawayDatabase.cs` copies:
  failure-atomic `CreateAsync` (cleanup drop after any partial create),
  guarded/logged `DropAsync` (`DB_ID` check, `ClearAllPools`, single-user
  rollback, errors logged to `Console.Error` and rethrown), plus
  `CleanupAfterFailedInitializeAsync` / `DatabaseExistsAsync` helpers.
- `InitializeAsync` cleanup wrappers on all 44 affected classes: the
  original body became `InitializeCoreAsync`; the wrapper catches, drops
  the half-created database, and rethrows.
- One probe test per project (`ThrowawayDatabaseCleanupTests`,
  `NFR_050_Dispose_RemovesThrowawayDatabase`) asserting a created database
  is gone after `DisposeAsync`.
- External cleanup for killed/crashed test hosts (unfixable in-process):
  `scripts/cleanup-throwaway-dbs.sh` — dry-run by default counts matching
  `^SupplyForge_[A-Za-z0-9]+_[0-9a-f]{32}$` databases; `--apply` drops them;
  refuses to run above 500 matches. Documented in `scripts/README.md` §5.

Verification (2026-12-10): build 0 errors / 0 warnings; format exit 0;
`scripts/test-all.sh` exit 0 — 1055/1055 across 17 projects (baseline
1047 + 8 probes). Leaked-database count by cleanup-script dry-run:
**0 before → 0 after** the full run (zero new leaks). An intermediate run
also showed 0 after a failure, via the same cleanup path.

Incidental flake fix (test-only): `CustomerPaymentIntegrationTests`
same-key tests evaluated `DateTimeOffset.UtcNow` twice, so the payload
hash differed between the two calls and the replay correctly raised
IDEM-04 payload mismatch (observed 2/5 pass). Both tests now capture one
timestamp per test (5/5 deterministic). No assertions changed; no
production code touched (`git diff bda255e -- src/` empty).

---

## 3. Remaining executable B1 requirements

| Requirement | PRD ID | Notes |
|---|---|---|
| HTTP endpoints (POST /api/v1/finance/invoices/generate, /process, /skip) | FIN-027, FIN-028, FIN-029 | Blocked: B-12 permission matrix |

---

## 4. Partially implemented B1 requirements

| Requirement | PRD ID | Status | Gap |
|---|---|---|---|
| `CustomerInvoiceId` set on Succeeded | FIN-037 (design note) | **Resolved by FIN-020 INC1/INC3 (2026-12-15):** `CustomerInvoice` created on process, `CustomerInvoiceId` linked, DB CHECK `CK_InvoiceGeneration_Succeeded_HasInvoice` added (file-only migration, not applied to dev DB) | — |
| Failed status is never set by production code | FIN-037, FIN-038, FIN-039 | **Resolved by FIN-020 INC3 (`f7bae03`):** creation failure inside `ProcessGenerationAsync` marks `Failed` in a fresh TXN (rowversion-guarded, FIN-028) and rethrows; FIN_029 unit test covers it | — |
| Retry reuses the `process:{id}` idempotency key | FIN-038, IDEM-07 | **Resolved by FIN-020 INC3 (D6):** per-attempt key `process:{id}:attempt:{n}`; Failed generations also reprocess directly via Process (FIN_036 redelivery) | — |
| Outbox dispatch / background retry | FIN-036 | Events written to outbox table; no dispatcher | OUT-03/OUT-07, no dispatcher owner |
| Invoice PDF generation | FIN-024 | Deferred (P2/PDF/email) | Not executable in B1 |
| Three-way match | FIN-003 | SupplierInvoice entity exists; match logic not yet implemented | Needs PRC PO data + INB receipt data via contracts |
| Supplier payments | FIN-010…014 | Not yet implemented | Next B2 priority after supplier invoice |

---

## 5. Completed B1 requirements (fully executable)

| Requirement | PRD ID | Status |
|---|---|---|
| Invoice generation state machine | FIN-027 | Complete + tested |
| Unique DispatchId constraint / idempotent replay | FIN-028 | Complete + tested |
| Manual skip with permission + reason + comment | FIN-029a | Complete + tested |
| Monitoring query | FIN-037 | Complete + tested |
| Reconciliation job | FIN-039 | Complete + tested (job, not just query) |
| Manual retry with permission check | FIN-038 | Complete + tested |
| Supplier invoice record | FIN-001 | Entity + DbSet + migration + unit tests |
| Same supplier + invoice number unique | FIN-002 | Unique index + unit tests (InMemory) + integration tests (SQL Server pending) |
| `CustomerInvoice` creation from dispatch snapshot (frozen prices, D8 remainder, D5 due date) | FIN-020, FIN-021 | Complete at service level (INC3 `f7bae03`); HTTP blocked by B-12 |
| Invoice financial statuses + derived overdue | FIN-022 | Complete at service level (INC1/INC3) |
| Issued invoice immutable (no mutation path) | FIN-023 | Complete at service level (FIN_023 test); corrections via FIN-025 deferred |
| Multiple invoices per SO | FIN-026 | Complete at service level (INC3); allocation across them INC4 (B2) |
| Failed marking + per-attempt process key | FIN-029, FIN-036, FIN-038 | Complete (INC3); resolves B1-CLOSEOUT §7 items 1–2 |

---

## 6. Git safety

- **Do not commit, push, merge, or apply migrations** without explicit owner approval.
- B1+B2 work is **committed** on branch `fix/plt-032-failclosed` at `1c4656d` (the earlier "uncommitted" note is obsolete). Stabilization edits on top of `1c4656d` are uncommitted on disk.
- Model snapshot: `FinanceDbContextModelSnapshot.cs` updated.
- No migration applied to shared dev DB.
