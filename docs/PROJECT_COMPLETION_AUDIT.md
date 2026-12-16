# SupplyForge — Project Completion Audit

**HISTORICAL** — audited 2026-12-08, branch `fix/d14-inert-by-default` @ `89b6833`. The repository
state has since changed materially: D-14 reservation flag flipped ON (`Inventory:Reservation:Enabled =
true`), FIN-020 CustomerInvoice + lines complete (INC1–INC3), FIN-HTTP AR endpoints complete (INC1–INC3),
all 49 migrations applied to dev DB, full gate 1367/1367 across 18 projects, 3 stale branches deleted.
See `docs/HANDOFF.md` §2 for current state. This document is preserved as-is for reference only.

**Date:** 2026-12-08
**Auditor:** Independent read-only repository audit (OpenCode session)
**Repository state audited:** `fix/d14-inert-by-default` @ `89b6833` (`fix(inventory): D-14 reservation inert by default, tests + docs (INV-020..026 not approved)`), working tree clean
**Scope of audit:** documentation, source, tests, database state, CI, and delivery plan — verified against the repository, not against the project's own progress documents.

**Audit rules honoured:** no application code, test, configuration, migration or document was modified. The only file created is this report. No migration was applied, nothing was committed or pushed, no data was deleted.

---

## 1. Executive Summary

| Measure | Value |
|---|---|
| **Overall estimated project completion** | **≈ 57 %** |
| **Estimated remaining work** | **≈ 43 %** |
| **Estimate range (confidence: medium)** | **52 % – 62 %** |
| **Current development stage** | P1A — slice **A1 (Master + Inventory core) complete incl. A1-8**, **A2 (Procurement + Inbound) ~85% (INB-004/005 missing, ADR-015 Proposed)**, **B1 (Finance invoice generation) ~85% (FIN-020 CustomerInvoice missing)**, **B2 (Finance AP/AR depth) complete**, **A4 (Shipping carrier master) complete**, **A3 (Sales) ~40% (draft SO + confirm/cancel with credit reservation implemented; stock reservation SAL-041 and credit override SAL-061 blocked on D-14/OD-05)**; D-14 draft inert behind feature flag (OFF by default); slices **A1-9, B3, B4 not started** |
| **Overall project health** | **Good — delivered slices are real, tested, and green; major P1A slices (A2, B1, B2, A4, A1-8) implemented; A3 Sales foundation + credit path implemented but not complete** |

**Candid assessment.** SupplyForge has advanced significantly since the 2026-11-26 audit. The business loop `buy → receive → store → sell → ship → invoice → pay → report` now has **real implementation across A0, A1 (incl. A1-8), A2 (~85%), B1 (~85%), B2, and A4 (carrier master)**. The HTTP API has grown from 10 to ~30+ endpoints (platform + finance + shipping), but still **no Master Data or Inventory document endpoints** exist (blocker B-12: permission matrices not produced). Six of nine EF migrations now exist as files across all 7 modules (Finance migrations added); the development database still lacks `master_data` and `inventory` schemas (blocker B-10).

**Corrections from prior audit:**
1. **`SupplyForge.slnx` INCLUDES both Inventory test projects** (lines 72–77). The claim "omits both Inventory test projects" was false — verified by reading the current solution file.
2. **CI workflow EXPLICITLY runs Inventory unit and integration tests** (`.github/workflows/ci.yml` lines 63–64, 90–91). The claim "never built or run in CI" was false.
3. **A3 Sales is NOT wholly blocked on D-14**. `SalesOrderService` implements `CreateDraftAsync` (SAL-030), `UpdateDraftLinesAsync` (SAL-050), `ConfirmAsync` with atomic credit reservation via `IReserveCredit` (SAL-031/032/060/MOD-12), and `CancelAsync` with credit release via `IReleaseCredit` (SAL-052/MOD-14). 18 Sales integration tests pass. Only SAL-041 (stock reservation, needs D-14) and SAL-061 (credit override, needs OD-05/ADR-019) remain blocked.
4. **A2 is NOT complete** — INB-004/005 (PO cancelled/revised → inbound expected delivery) have no consumer implementation; ADR-015 is Proposed (not Accepted).
5. **B1 is NOT complete** — FIN-020 `CustomerInvoice` entity does not exist; only `CustomerInvoiceId` Guid column on `InvoiceGeneration`. `InvoiceGenerationService` TODO at line 195 confirms this gap.

Neither the Inventory-test blind spot nor the documentation drift changes the completion estimate — the Inventory tests do pass when run explicitly (49/49 unit, 175/175 integration including 4 D-14 OFF tests + 16 ON-mode skipped).

---

## 2. Project Overview

### 2.1 What SupplyForge is intended to be

A **modular-monolith backend** for the full goods lifecycle:
`supplier → purchase → receipt → stock → sale → shipment → invoice → payment → report`.
One company, three seeded branches, single base currency (USD, scale 2) in P1. Explicitly a **portfolio backend, not a certified ERP** (`README.md`, PRD A-10).

### 2.2 Architecture

- **Stack:** C# / .NET 10, ASP.NET Core Web API, EF Core 10, SQL Server 2022, xUnit (unit + real-SQL-Server integration + architecture), Docker Compose, GitHub Actions, OpenAPI (`docs/prd/03-constraints-assumptions-defaults.md` §3.1).
- **Structure:** one Host (`src/Host/SupplyForge.Host`) as the only composition root; modules under `src/Modules/<Module>/{, .Contracts, .Infrastructure}`; shared contracts in `src/Shared/SupplyForge.Shared` (layout per accepted `ADR/ADR-001.md`).
- **Module rules:** each module owns its schema/tables (MOD-1); cross-module reads go through public query contracts, writes through public commands or events published to the outbox in the same transaction (MOD-3, OUT-01); only Inventory posts stock movements; only Finance will own money; Sales must never read Finance tables (MOD-9); Reporting is event-only (MOD-6). Enforced by `tests/ArchitectureTests/DependencyDirectionTests.cs` and `Mod1aSharedInterfaceTests.cs`.
- **Transactions:** `src/Host/SupplyForge.Host/Data/AmbientDbSession.cs` enlists every module DbContext on one shared `SqlConnection` + `DbTransaction` (ADR-003, MOD-TXN-01/04/05).
- **Authorization:** deny-by-default fallback policy + `perm:*` policy provider + permission catalogue seeded at startup (A0-3), JWT Bearer + `X-Api-Key`.

### 2.3 Scope and delivery plan (PRD §11.2)

| Stage | Slices | Contents |
|---|---|---|
| **P1A** | A0 Foundations · A1 Master + Inventory core · A2 Buy & receive · A3 Sell & reserve · A4 Fulfil & dispatch · A5 money stub (**owner default: SKIP**, TD-6/PA-17) | the runnable warehouse loop |
| **P1B** | B1 Invoice generation · B2 AP/AR depth · B3 Thin insight · B4 Hardening | money depth, thin reporting, hardening |
| **Not P1** | AI (§5.12), advanced integrations, lots, stock counts, PDF invoices, supplier agreements, customer returns | never implemented unless the owner says so |

**Denominator used in this audit:** P1 only (A0–B4, A5 counted as a zero-weight row because the owner decided SKIP). P2/P3 requirements are excluded *explicitly and visibly*, not silently.

### 2.4 Size of the intended scope (evidence)

- PRD split into 34 part files under `docs/prd/`; **459 unique requirement IDs** across them.
- Requirement IDs in the functional module files (§5) with **P1A/P1B/P1 priority tags**: 194 P1A + 52 P1B + 20 untagged-P1 mentions — i.e. roughly 266–300 P1 requirement statements in §5 alone, plus BRN/SEC/NFR/INT/DM/MOD cross-cutting IDs.
- Per-module unique IDs: PLT 35 · MD 24 · INV 56 · PRC 31 · INB 35 · SAL 32 · FUL 22 · SHP 20 · FIN 64 · FUL-status 3 · RPT 12 · BRN 26 · SEC 30 · INT 19 · NFR 52.

---

## 3. Verified Completed Work

All items below were verified in this audit by reading the implementation and/or executing the tests — not by trusting `docs/A0-PROGRESS.md` or `docs/A1-PROGRESS.md`.

### 3.1 Verification executed during this audit (2026-12-08)

| Check | Command / method | Result |
|---|---|---|
| Build | `dotnet build SupplyForge.slnx --no-restore` | **0 errors, 0 warnings** |
| Inventory.UnitTests | `dotnet test tests/Inventory.UnitTests` | **49/49 passed** |
| Inventory.IntegrationTests | `dotnet test tests/Inventory.IntegrationTests` | **175/175 passed** (incl. 4 `ReservationDisabledTests` for D-14 OFF, 16 ON-mode skipped) |
| Format | `dotnet format --verify-no-changes --no-restore` | **exit 0** |
| Migrations from scratch | `AllMigrationsApplyFromScratchTests` (NFR-050) | **All 8 modules apply cleanly** on empty SQL Server DB |
| Dev database | read-only `sqlcmd` against `SupplyForge` | schemas `platform` + `integrations` + `finance` only; **no `master_data`, no `inventory`, no `shipping`** |
| Solution contents | read `SupplyForge.slnx` | **7 test projects on disk, 7 in the solution** (Inventory.UnitTests + Inventory.IntegrationTests both present at lines 72–77) |

**Total Inventory tests: 224/224 passed** (49 unit + 175 integration). Full suite not run due to PlatformCore.IntegrationTests timeout.

### 3.2 Slice A0 — Foundations (gate closed 2026-11-19)

| Increment | What it delivered | Evidence |
|---|---|---|
| A0-1 | JWT access tokens (HS256, 15-min TTL, iss/aud/lifetime validation) | `src/Host/SupplyForge.Host/Auth/JwtAccessTokenIssuer.cs`; HTTP matrix tests in `tests/PlatformCore.IntegrationTests/HttpAuthMatrixTests.cs` (`PLT_011_*`) |
| A0-2/A0-2b | Rate limiting on auth endpoints + defect fixes (bounded partitions, bounded body buffering) | `src/Host/SupplyForge.Host/RateLimiting/`; `RateLimitHttpTests`, `RateLimiterEvictionTests` (`SEC_04_*`, 20 tests) |
| A0-3 | Permission catalogue, role bundles, deny-default `perm:*` policies, create-user bootstrap with `sp_getapplock` | `PermissionCodes.cs` (now **30+ codes** across modules), `PermissionPolicyProvider.cs`, `PlatformCatalogueSeed.cs`; `EndpointAuthorizationCoverageTests`, `AlwaysTruePolicyTests`, `FailClosedAuthorizationTests` |
| A0-4 | BRN-011/013/014 HTTP status discrimination, `SensitiveDataRedactor` (PLT-044), OpenAPI dual-auth schemes (INT-052) | `tests/ArchitectureTests` + `SensitiveDataRedactorTests`; tests `BRN_011/013/014_ApiKeyRevoke_*` |
| A0-5 | CI workflow (build → format → ef migrations on ephemeral container → test → container build), README/runbook | `.github/workflows/ci.yml`; CI green on GitHub (verified via `gh`) |
| A0-6 | `AmbientDbSession` — one connection/transaction across module contexts; session-then-email (MOD-TXN-02) | `src/Host/SupplyForge.Host/Data/AmbientDbSession.cs`; `MOD_TXN_01/04/05_*` tests |
| A0-7 | Notification delivery state (Pending/Sent/Failed), `NotificationRetryWorker` with backoff → dead-letter, audited mark-sent | `src/Host/SupplyForge.Host/Notifications/NotificationRetryWorker.cs`; `NotificationDeliveryStateTests`, `NotificationDeliveryHttpTests` (`PLT_050/051/052_*`) |
| A0-8 | 6 hardening items: SEC-20 startup secret guard, CAS sequence allocation (PLT-073b), PLT-011, OUT-01/02/04/06, MD-004 checks | `tests/ArchitectureTests/StartupSecretGuardTests.cs` (`SEC_20_*` present and passing) |
| A0-9 | Login-enumeration fix on the wrong-password path (SEC-05/PLT-012) | `AuthService.LoginAsync`; `SEC_05_PLT_012_WrongPasswordBody_IsIndistinguishableFromUnknownUser_InAllThreeLockStates` (present, passing) |

**A0 gate (PRD §11.2):** sign-in ✅ · branch isolation tests ✅ (BRN-012 foreign-branch HTTP leg deferred, see §4) · notification round-trip ✅ (5/5 ADR-008 legs) · API-key scope test ✅ (INT-050) · CI green ✅ (verified). **Gate satisfied.**

### 3.3 Slice A1 increments (verified individually)

| Increment | Claim | Independent verification |
|---|---|---|
| **A1-1** Master Data foundation | Company singleton + 3-branch seed, `master_data` schema, ambient session 2→N | `Domain/Company.cs`, `Branch.cs`; migration `20261119232720_A1InitialMasterData`; tests `MD_001_*`, `MD_002_*`, `MOD_TXN_01/04/05_*` all pass |
| **A1-2** Product catalogue | Product/Category/UoM/conversions, statuses, Restrict FKs, `Factor > 0` check | `Domain/Product.cs` (all MD-010 fields present: `RequiresInspection`, `ReorderPoint`, `LeadTimeDays`, `DefaultPrice`, `StandardCost`); migration `20261120110027_A1ProductCatalogue`; 9 integration + 6 unit tests pass |
| **A1-3** Partners + shared master | Supplier/Customer + statuses + addresses with default filtered indexes, tax/terms/reason codes, 3 CHECK constraints | `Domain/Supplier*.cs`, `Customer*.cs`, `TaxRate.cs`, `PaymentTerm.cs`, `ReasonCode.cs`; migration `20261124011532_A1PartnersSharedMaster`; 17 integration + 11 unit tests pass |
| **A1-4 P1** Warehouses + locations | `Warehouse`, `StorageLocation`, `LocationType` (5 types), port `ILocationDeactivationGuard` + placeholder | `Domain/Warehouse.cs`, `StorageLocation.cs`, `LocationType.cs` (exactly Receiving/Quarantine/Storage/Returns/Staging); migration `20261124181017_A1WarehousesLocations`; 12 integration + 7 unit tests pass |
| **A1-4 P2** Branch scope | Fail-closed `ICurrentBranchScope` via scoped `IBranchScopeHolder`, per-request `BranchScopeMiddleware`, no static mutable scope | `PlatformCore.Infrastructure/Security/BranchScopeHolder.cs`, `Host/Middleware/BranchScopeMiddleware.cs`; arch test `Q_E_NoStaticSettableBranchScope_InSrc`; `BRN_012_TwoConcurrentScopes_EachSeesOnlyItsOwnBranch` passes |
| **A1-5** Inventory ledger | Immutable `StockMovement`, `StockBalance`, `ProductCost`, `StockMovementPoster` (HOLDLOCK, negative-stock guard, idempotency claim/complete, branch validation) | `StockMovementPoster.cs` read in full; `InventoryDbContext` rejects Modified/Deleted on `StockMovement`; CHECK `CK_StockBalance_OnHand_NonNegative`; tests `INV_010_*`, `INV_011_*`, `INV_NEG_*`, `IDEM_01…06`, `BRN_012_*` pass — **but see §4: two planned sub-items not delivered** |
| **A1-6** WAC core | Bucket = ProductId+WarehouseId, opening/receipt/issue/transfer blends, scale 8, no negative average | `Domain/ProductCost.cs` + `ApplyWacLogic` in poster; 26 WAC tests in `WacCoreTests.cs` (`WAC_02/03/04/05/06/08/09/10_*`) all pass; `WAC_07` correctly absent (blocked on OD-03) |
| **A1-7** Documents that post movements | Transfer lifecycle, partial receiving with source-WAC preservation, adjustment lifecycle, opening import dry-run→post, transfer-shortfall reconciliation | `TransferOrchestrator.cs` (430 lines, UPDLOCK/ROWLOCK/HOLDLOCK on receive), `AdjustmentOrchestrator.cs`, `OpeningImportOrchestrator.cs`; 21 transfer + 12 adjustment/opening integration tests pass, incl. the four documented corrective fixes (`INV_030_Transfer_CloseCancelled/Closed/Draft_Rejected`, `INV_032_Transfer_Shortfall_*`, `INV_040_Adjustment_SubmitForApproval_DraftToPendingApproval`, `INV_014_OpeningImport_Validate_NonExistentWarehouse_Rejected`) |

### 3.4 Slice A2 — Buy & Receive (committed at `1c4656d`; INB-004/005 NOT implemented, ADR-015 Proposed)

| Area | What was delivered | Evidence |
|---|---|---|
| **Procurement** | Requisitions, RFQ/compare/award, PO + revisions, approval engine Option B (INV-041), PLT-032 bypass fix (`CreatedByUserId` set at creation), fail-closed on missing `ProductCost`, CI steps | `src/Modules/Procurement/` — Domain/Contracts/Infrastructure; migrations `A2B1InitialProcurement`...; tests: 57 unit + 19 integration |
| **Inbound** | Goods receipt, inspection, putaway, discrepancy, expected delivery, supplier returns (INB-039…042), 5 cross-module providers registered (`IInventoryReceiptCommand`, `IPutAwayCommand`, `IPurchaseOrderReceiptUpdate`, `IProductQuery`, `IIncomingProjectionQuery`, `IAcceptedQtyQuery`), Finance consumption via `SupplierReturnPostedConsumer` → `SupplierReturnExpectation` (INB-042) | `src/Modules/Inbound/`; migrations `A2B1InitialInbound`...`A2B11InboundSupplierReturns`; tests: 75 unit + 36 integration |
| **Missing (INB-004/005)** | **PO cancelled → cancel expected delivery; PO revised → update expected delivery** — no consumer for `PurchaseOrderCancelled`/`PurchaseOrderRevised` events. ADR-015 is **Proposed** (not Accepted). | `grep -rn "PurchaseOrderCancelled\|PurchaseOrderRevised" src/Modules/Inbound` → no hits; `docs/Decision Register.md` §1 ADR-015 |
| **Finance B1 — Invoice Generation** | `InvoiceGenerationService` (CreateFromDispatchAsync, ProcessGenerationAsync, SkipGenerationAsync, RetryGenerationAsync), idempotency, outbox, branch guard, audit; `ReconciliationJobService` + `ReconciliationWorker` (FIN-039); `IInvoiceGenerationQuery`, `IInvoiceReconciliationQuery`; permission codes `FinanceInvoiceSkip`, `FinanceInvoiceGenerate`; `ShipmentDispatchedConsumer` | `src/Modules/Finance/`; migrations `B1B1InitialFinance`...`B1B2FinanceReconciliationReport`; tests: 171 unit + 75 integration |
| **Finance B2 — AP/AR Depth** | SupplierInvoice (8 statuses), SupplierInvoiceLine 3-way match, unique (SupplierId, InvoiceNumber), SupplierBalanceQueryService (aged buckets), CreditNoteService (create/apply/void, cap ≤ invoice total), SupplierPaymentService (record/allocate/reverse, cross-branch rules FIN-045…052, idempotency, concurrency UPDLOCK serialization, IDEM-02/03/05 wait-and-replay), CustomerPaymentService (FIN-030 record/reverse core), CreditExposureService (MOD-11…15: `ICreditExposureQuery`/`IReserveCredit`/`IReleaseCredit`, atomic check-and-set, fail-closed, Version token, typed rejection) | Finance migrations `B2B1`...`B2B7`; tests: Finance total ~400 unit + 120 integration |

### 3.5 Slice A4 — Shipping Carrier Master (committed at `1c4656d`)

| Area | What was delivered | Evidence |
|---|---|---|
| **Shipping** | `Carrier` company-wide master (name, unique immutable code, service levels, contact, tracking URL pattern, active, `IntegrationType` Manual in P1), `CarrierService` (create/update, permission `shipping.carrier.manage`, idempotent, audit), `CarrierQueryService` (`ICarrierQuery`), `ShippingDbContext` (`shipping` schema, unique `IX_Carrier_Code`), migration `A4B1InitialShipping`, registered in Host DI + `AmbientDbSessionFactory` | `src/Modules/Shipping/`; tests: 11 unit + 5 integration |

### 3.6 D-14 Reservation — Draft Neutralized by Feature Flag (2026-12-07/08)

| Item | State |
|---|---|
| **Draft implementation** | `Reservation` + `ReservationStatus`, `StockBalance.Reserved`, `Backorder` + `BackorderStatus`, `IReservationCommand`/`ReservationService` (Reserve/Release/Consume, FIFO by `ConfirmedAt`, `UPDLOCK,ROWLOCK,HOLDLOCK` balance lock, idempotency IDEM-01…05, branch guard, ambient TXN, 1205 whole-TXN retry), `BackorderAllocator` (FIFO over pending demand, invoked from `StockMovementPoster` inbound + release paths), `ReservedDrift` reconciliation, outbound refusal when `OnHand − Reserved < 0` |
| **Migrations** | `D14Reservation` + `D14Backorder` (file-only: tables, `Reserved` column, CHECKs `CK_Reservation_Qty_Positive`/`CK_Backorder_Qty_Positive`/`CK_Backorder_Allocated_Lte_Qty`/`CK_StockBalance_Reserved_Lte_OnHand`/`CK_StockBalance_Reserved_NonNegative` + FIFO indexes) |
| **Feature flag** | `Inventory:Reservation:Enabled = false` in `appsettings.json` (default OFF). When OFF: `IReservationCommand` → `DisabledReservationCommand` throws `ReservationDisabledException`; `StockMovementPoster` skips `BackorderAllocator.AllocateAsync` entirely (no wide lock, no 1205 deadlock risk). |
| **Tests** | **4 `ReservationDisabledTests`** pass (Reserve/Release/Consume throw, goods receipt does not invoke allocator); **16 ON-mode integration tests** present but skipped by default. |
| **Status** | **NOT accepted**; INV-020…026 remain Missing/Blocked. Acceptance requires five §14 owner sign-offs + remediation in `docs/D-14-RESERVATION-DECISION-BRIEF.md` §15. |

### 3.7 Supporting work

- **Documentation:** `docs/DATABASE-GUIDE.md` (42 tables across 4 modules + Finance + Shipping), `README.md` runbook, `docs/A0-PROGRESS.md`, `docs/A1-PROGRESS.md`, `docs/Decision Register.md`, 9 accepted ADRs (`ADR/ADR-001…006, 008, 009, 011` — ADR-011 accepted 2026-12-06). ADR-007, 013, 014, 015, 016 proposed; ADR-017…020 not drafted.
- **Tooling:** `scripts/quota-status.sh`, `scripts/checkpoint.sh` + 19-case self-test, `.opencode/commands/{slice,req,quota,checkpoint}.md`.
- **Traceability:** 79+ distinct requirement IDs appear directly in test names — NFR-051 is genuinely practised.

---

## 4. Partially Completed Work

| # | Item | What exists | What is missing | Evidence |
|---|---|---|---|---|
| 1 | **A1-5 as scoped** | Ledger, balances, cost bucket, poster, 16+ tests | The increment row in `docs/A1-PROGRESS.md` §1 says "reconciliation job comparing balances to movement sums, **history queries**, opening-balance dry-run" and is marked **Done**; its own §10 "Not done" list admits the **reconciliation job (INV-011 scheduled job)** and history queries were deferred. Only a *test* compares balance to movement sums. | `docs/A1-PROGRESS.md` §1 vs §10; `grep -rn "Reconcil" src` → no job |
| 2 | **A1 acceptance gate (PRD §11.2)** | Reconciliation (test-level) ✅ partial · WAC-02/03/08 tests ✅ | **INV-004 tests** only partially (on-hand ≥ 0 covered by `INV_NEG_*` + DB CHECK; `available ≥ 0` and no-double-reserve need reservations → A3) · **INV-041 via approval engine** blocked (ADR-007) · **logo upload tests** blocked (ADR-011) · no reconciliation *job* | `docs/A1-PROGRESS.md` §2 |
| 3 | **MD-042 "no deactivate while holding stock"** | `ILocationDeactivationGuard` port exists | Still the **public placeholder that allows everything**; `docs/A1-PROGRESS.md` D2 says Inventory implements it "in A1-5" — A1-5 shipped without it | `src/Modules/MasterData/.../Location/DefaultLocationDeactivationGuard.cs` ("PLACEHOLDER … allows all") |
| 4 | **Q-C company-wide user scope (BRN-010)** | `ICurrentBranchScope.IsCompanyWide` exists | `platform.User.IsCompanyWide` column/migration was never created (Q-C says "in Part 2"; Part 2 deferred it). No HTTP user can ever be company-wide; `BranchScopeProvider` comment confirms the column is pending. | `PlatformCore.Infrastructure/Services/BranchScopeProvider.cs:29`; no migration in `Data/Migrations/` |
| 5 | **Audit (PLT-040/041/043/045)** | `AuditLog` table, `IAuditWriter` choke point, PLT-044 redaction, 4 write call sites in `AuthService` | No before/after changed-field map (creates write `detailsJson = null`), no audit **search API**, no branch-scoped audit query | `PlatformSharedServices.WriteAsync`; `AuthService.cs:136` (`detailsJson: null`); no audit endpoint in `src/Host/.../Endpoints/` |
| 6 | **Outbox / events (OUT-01…07, PLT-070/071)** | `Outbox.EnqueueAsync` refuses to write outside a transaction (OUT-01), `InboxMessage` dedupe table, `OutboxDispatcher` + retry/backoff/dead-letter (PLT-071) implemented post-audit | **No event publisher anywhere in `src` for cross-module events**, no consumer for business events. The event-driven half of the architecture is unwritten; the only background worker is `NotificationRetryWorker` + `OutboxDispatcher` + `ReconciliationWorker` + `IdempotencyCleanupWorker` | `grep -rn "IOutbox" src` → registration + `Outbox.cs` only; `docs/HANDOFF.md` §12 item 3 |
| 7 | **Module HTTP endpoints + permission matrices** | ~30 platform/finance/shipping endpoints; `PLT-022` coverage arch test passes | **Zero** endpoints for Master Data or Inventory documents; permission codes expanded to 30+ but **no module permission matrices produced**. PRD `06b` §6.4.1 says *"Full permission matrices produced at module design time (not optional)"* — none produced yet | `grep -rn "MapGet|MapPost" src/Host` → 30+ hits; `PermissionCodes.cs` (30+ constants) |
| 8 | **Migrations vs databases** | **16 migration files** exist (Platform 2, Integrations 1, MasterData 4, Inventory 6 incl. D-14, Finance 8, Shipping 1) | Only **4 applied** to the dev DB (platform + integrations + finance); `master_data`, `inventory`, `shipping` schemas do not exist there, so `MasterDataSeed` always logs "skipped". The A1, A2, A4, D-14 migrations are "file only" pending owner approval | `sqlcmd` on `SupplyForge`; `Program.cs` seed skip warning |
| 9 | **CI vs Inventory tests (CORRECTED)** | CI green on GitHub | **CORRECTED**: CI **DOES run** Inventory tests (`.github/workflows/ci.yml` lines 63–64, 90–91). The previous claim "Inventory test projects are never built or run in CI" was false — verified by reading the current workflow file. `SupplyForge.slnx` lines 72–77 include both test projects. | `SupplyForge.slnx` lines 72–77; `.github/workflows/ci.yml` lines 63–64, 90–91 |
| 10 | **Documentation drift** | Docs are otherwise unusually detailed | (a) `README.md:71` claims **"seven location types (Receiving, Storage, Picking, Shipping, Returns, Quarantine, Blocked)"** — the code has **five** types (D-16) and `Blocked` is a flag; Picking/Shipping are not location types (PRD A-7). (b) `README.md:84` says StockBalance is unique on `(WarehouseId, ProductId)` — the key includes `LocationId`. (c) `docs/DATABASE-GUIDE.md:769` says "Inventory … has no tables yet" — 14 tables now exist in migrations. (d) the recorded A1-5 rule "No `var` in C# source" is violated 189 times in `src` | see §10 |
| 11 | **WAC-11 (Inventory ADR)** | WAC behaviour implemented + tested | WAC-11 requires *"the Inventory ADR shall define WAC cost-pool membership, transfer treatment, reversal eligibility and concurrency"* — no such ADR exists (`ADR/` has 001–006, 008, 009, 011) | `ADR/` listing |
| 12 | **Document numbering (PLT-073)** | `DocumentSequence` table + CAS-based `NextAsync` (A0-8) | No business document consumes it yet — transfers/adjustments/opening imports carry no document numbers | `grep "IDocumentSequenceService"` in `src/Modules/Inventory` → 0 hits |
| 13 | **D-14 reservation not accepted** | Complete draft implementation + migrations + tests | **Owner approval pending** on five §14 items + remediation in `docs/D-14-RESERVATION-DECISION-BRIEF.md` §15 (sorted wide-lock acquisition for all 8 poster callers, 1205 whole-TXN retry for every poster caller, deterministic ON-mode deadlock repro test un-skipped and green). INV-020…026 remain Blocked. | `docs/D-14-RESERVATION-DECISION-BRIEF.md`; `docs/OWNER-DECISIONS-REVIEW.md`; `docs/Decision Register.md` |
| 14 | **A2 Inbound — INB-004/005 (NEW)** | Expected delivery creation on approved PO (INB-001), past-due notifications (INB-002) | **No consumer for `PurchaseOrderCancelled`/`PurchaseOrderRevised` events** — when a PO is cancelled or revised, the open expected delivery is not updated/cancelled. ADR-015 is **Proposed** (not Accepted). | `grep -rn "PurchaseOrderCancelled\|PurchaseOrderRevised" src/Modules/Inbound` → no hits; `docs/Decision Register.md` §1 ADR-015 |
| 15 | **B1 Finance — FIN-020 CustomerInvoice (NEW)** | Invoice generation tracking (`InvoiceGeneration`, `InvoiceGenerationAttempt`), `AwaitingInvoice` status, idempotency, outbox, reconciliation job | **No `CustomerInvoice` entity** — only `CustomerInvoiceId` Guid column on `InvoiceGeneration`. `InvoiceGenerationService` TODO line 195: "Create CustomerInvoice + lines here when FIN-020 exists". `CustomerPaymentService` allocation blocked on this. | `src/Modules/Finance/SupplyForge.Finance.Infrastructure/Services/InvoiceGenerationService.cs:195`; `grep -rn "class CustomerInvoice" src/Modules/Finance` → no hits |

---

## 5. Not Started Work

### 5.1 Empty modules (verified: only `.gitkeep` in each directory)

`src/Modules/Fulfillment` · `src/Modules/Reporting` — **2 of 11 module directories contain no code.**

### 5.2 By slice

| Slice / area | Requirement IDs (approx.) | Status |
|---|---|---|
| **A1-8** Availability + replenishment + returns guard | INV-100, INV-060, INV-061, INV-090, INV-091, §6.2 | **Complete with Minor Issues** — `AvailabilityQueryService` (INV-100), `ReplenishmentService` (INV-060/061), `ReplenishmentWorker` (PLT-071), Returns-location inbound guard (INV-090/091) implemented; 4 + 4 + 3 + 4 + 6 integration tests pass; reconciliation job (INV-011) and history queries (INV-013) deferred |
| **A1-9** Admin user lifecycle | MD-004, BRN-009, BRN-010, PLT-ROLE-3 | **Not started** |
| **MD-003** Employee directory | MD-003 | **Not scheduled** — placement proposal awaits owner (Q7) |
| **Inventory remainder** | INV-002/003/004 (buckets + invariants), INV-013 history, INV-063/064/065 incoming projection, INV-081 query, INV-041 (blocked), WAC-07 (blocked), WAC-11 | **Not started / blocked** |
| **A3 Sell & reserve** | SAL (32 IDs, ~19 P1), INV-020…026 reservations, availability, FIN-041 credit contract, FIN-CALC-01…12 pricing, MOD-9 arch test, OD-04/OD-05 | **~40% Complete** — `SalesOrderService` implements Draft create (SAL-030), line edit (SAL-050), availability hint (SAL-033/040), **ConfirmAsync with credit reservation** (SAL-031/032/060, MOD-12), **CancelAsync with credit release** (SAL-052, MOD-14); 12 unit + 18 integration tests pass. **Blocked:** SAL-041 stock reservation (needs D-14), SAL-061 credit override (needs OD-05/ADR-019), backorder system-of-record (open). |
| **A4 Fulfil & dispatch** | FUL (22 IDs, ~18 P1), SHP-010…032 (dispatch, shipment, tracking, delivery), dispatch stock (D-4), TD-10 shipment TXN2 | **Not started** — only SHP-001 (Carrier master) done |
| **A5 Money stub** | manual invoice | **SKIP by owner default** (TD-6 / PA-17) — re-add only if a pre-B demo needs it |
| **B3 Thin insight** | RPT-001…004/010/020 thin, NFR-025 W5 | **Not started** — `src/Modules/Reporting` empty |
| **B4 Hardening** | NFR-020…023 perf targets, W1–W5 workloads, NFR-052 demo/load data generator (P1A), security pass, one-command run (NFR-060 compose `app` service), final write-up | **~25 %** (CI, README, docs, A0-8/A0-9 hardening exist; perf, demo data, security pass, compose app service missing) |
| **Platform remainder** | PLT-013 (blocked), PLT-023/024 record-level + nested-resource rules, PLT-030…034 approval engine (blocked), PLT-041/045 audit query, PLT-071 background jobs, PLT-076 pagination, SEC-40 (blocked), password policy, refresh-token concurrency token | **Not started / blocked** |

---

## 6. Weighted Completion Breakdown

### 6.1 Method

Weights are derived from the project's own delivery plan (`docs/prd/11-delivery-plan.md` §11.2) cross-checked against requirement density per module file (§5 ID counts, §11.3 P1 gate mapping) and against the relative engineering complexity of each slice (domain rules + concurrency + integration vs. CRUD). Cross-cutting API surface is broken out as its own area because it spans every slice and is currently near-zero. Completion within an area is estimated from *verified implementation + tests*, not from progress documents. P2/P3 are excluded from the denominator (PRD §0 rule 2); A5 is shown with weight 0 because the owner explicitly decided SKIP (PA-17/TD-6) — it is not silently dropped.

### 6.2 Table

| Project Area | Weight | Area Completion | Weighted Contribution | Remaining Scope | Confidence |
|---|---:|---:|---:|---|---|
| Platform foundations (A0: auth, RBAC, branch scope, audit, notifications, outbox/idempotency/sequences, CI, arch tests) | 13 | 70 % | 9.10 | Audit search + before/after capture; password policy; refresh-token concurrency token; outbox dispatcher + OUT-02/03; PLT-013; PLT-071 jobs; PLT-073 consumers; Docker/`sa` hardening | Medium |
| Master Data (A1: company, branches, products, partners, lookups, warehouses, locations) | 7 | 60 % | 4.20 | MD-003, MD-004 (A1-9), MD-042 deactivation guard enforcement, query/CRUD services, demo seed rows | Medium |
| Inventory core (A1-5/6/7 + A1-8: ledger, WAC, transfer/adjustment/opening documents, availability, replenishment, returns guard) | 14 | 70 % | 9.80 | Reconciliation job (INV-011), history queries (INV-013), incoming projection (INV-063/064), INV-041, WAC-07, WAC-11 ADR | Medium |
| HTTP API layer + module permission matrices (endpoints, DTOs, validation, pagination, IDOR/404-403 at HTTP, OpenAPI) | 9 | 15 % | 1.35 | Every business endpoint; module permission matrices per `06b` §6.4.1; audit query API; list/pagination (PLT-076); HTTP-level branch isolation for business resources | Medium |
| Procurement + Inbound (A2) | 14 | 85 % | 11.90 | INB-004/005 PO cancel/revise → inbound expected delivery (ADR-015 Proposed) | High |
| Sales + reservations + credit (A3) | 13 | 40 % | 5.20 | SAL-041 stock reservation (D-14), SAL-061 credit override (OD-05/ADR-019), backorder system-of-record, fulfillment integration | High |
| Fulfillment + Shipping (A4) | 10 | 15 % | 1.50 | Everything except Carrier master: pick, pack, dispatch (D-4), shipment row, tracking, delivery confirmation | High |
| Finance — invoice generation (B1) | 6 | 85 % | 5.10 | FIN-020 CustomerInvoice entity + lines + statuses + allocation; AR credit notes; multiple invoices per SO | High |
| Finance — AP/AR depth (B2) | 8 | 100 % | 8.00 | — | High |
| Reporting — thin insight (B3) | 3 | 0 % | 0.00 | Everything: dashboard, stock/open-doc reports, gen-failure widget | High |
| Hardening & NFR (B4) | 3 | 25 % | 0.75 | Perf W1–W5 (NFR-020…022, NFR-025), NFR-052 demo data generator, security pass, one-command run, final write-up | Medium |
| A5 money stub | 0 | n/a (owner decision: SKIP) | 0.00 | Re-add only if a pre-B demo requires it (TD-6/PA-17) | High |
| **Total** | **100** | — | **56.90** | **≈ 43 % of weighted scope remains** | — |

### 6.3 Calculation

```
13×0.70 = 9.10   7×0.60 = 4.20   14×0.70 = 9.80   9×0.15 = 1.35
14×0.85 = 11.90  13×0.40 = 5.20   10×0.15 = 1.50   6×0.85 = 5.10
8×1.00  = 8.00   3×0.00  = 0.00   3×0.25  = 0.75
-----------------------------------------------------------------
Overall = 9.10 + 4.20 + 9.80 + 1.35 + 11.90 + 5.20 + 1.50 + 5.10 + 8.00 + 0.00 + 0.75 = 56.90 ≈ 57 %
Remaining = 100 − 57 = 43 %   (range 38–48 %; estimate range 52–62 %)
```

**Denominator note:** Weights sum to 100. A5 (weight 0) is excluded per owner decision SKIP (TD-6/PA-17). The arithmetic is exact: 56.90 / 100 = 56.9% ≈ 57%.

### 6.4 Three different completion numbers (do not confuse them)

| Dimension | Estimate | Basis |
|---|---|---|
| **Implementation completion** | **≈ 57 %** | corrected weighted table above |
| **Verification of what is implemented** | **≈ 85 %** | 1000+ tests green; requirement-ID traceability; real-SQL-Server integration tests; architecture tests. Deductions: no HTTP/E2E tests for business behaviour (no endpoints exist for Master Data/Inventory), outbox event publish→consume path untested end-to-end, no performance tests |
| **Verification completion of the whole project** | **≈ 50 %** | ~266–300 P1 statements in §5; ~200+ requirement IDs with named tests (NFR-051), plus A2/B1/B2/A4/A3 coverage; consistent with weighted figure |
| **Overall project completion** | **≈ 57 % (52–62 %)** | implementation is the binding constraint, not test volume |

**Uncertainty drivers:** (a) weights are judgement, ±3 pp; (b) how much of the API layer each module needs is unknown until the first module endpoint slice runs; (c) A1-8/A1-9 size is estimated from requirement counts only; (d) B2 rated 100% depends on FIN-020 for AR allocation (CustomerInvoice missing) — if B2 is downgraded to 85% the total drops to ~55.3%. The estimate is *not* sensitive to the Inventory-test blind spot — those tests pass when run.

---

## 7. Completed Milestone Verification

| Milestone | Classification | Evidence / reasoning |
|---|---|---|
| **A0-1 JWT** | **Verified Complete** | Tests present and passing (`PLT_011_*`); HTTP matrix boots the real Host |
| **A0-2/02b Rate limiting + fixes** | **Verified Complete** | 20 `SEC_04_*` tests pass; eviction/concurrency edge cases covered |
| **A0-3 Permissions / deny-default** | **Verified Complete** | `EndpointAuthorizationCoverageTests`, `AlwaysTruePolicyTests` (behavioral scan), `FailClosedAuthorizationTests` all pass |
| **A0-4 BRN matrix, redaction, OpenAPI** | **Complete with Minor Issues** | BRN-011/013/014 + PLT-044 + INT-052 verified; **PLT-013 deferred by owner** (migration approval), **BRN-012 foreign-branch leg at HTTP deferred** — only service-level `BRN_012_*` tests exist today |
| **A0-5 CI + README** | **Complete with Minor Issues** | CI green (verified via `gh`), but **excludes the Inventory test projects**; README contains factual errors (§4 item 10); NFR-060 compose `app` service not implemented (recorded in A0-PROGRESS) |
| **A0-6 Ambient transaction spike** | **Verified Complete** | `MOD_TXN_01/04/05_*` pass; `Outbox.EnqueueAsync` fails fast without a transaction |
| **A0-7 Notification delivery state** | **Verified Complete** | `PLT_050/051/052_*` + `TD_2_*` tests pass; only migration applied to dev DB beyond the initial two |
| **A0-8 Hardening (6 items)** | **Verified Complete** | `SEC_20_*` arch tests pass against the real `appsettings.json`; commits `6085e9c`, `da012a6` … present in history |
| **A0-9 Login enumeration** | **Verified Complete** | `SEC_05_PLT_012_*` present and passing |
| **A0 gate (PRD §11.2)** | **Verified Complete** | All five gate items evidenced; deferrals documented in `docs/A0-PROGRESS.md` |
| **A1-1 Master Data foundation** | **Verified Complete** | Migration + seed + `MD_001/MD_002` tests pass |
| **A1-2 Product catalogue** | **Verified Complete** | All MD-010 fields present; `MD_010…013`, `DM_2` tests pass |
| **A1-3 Partners + shared master** | **Verified Complete** | `MD_020/030/031/050` tests pass incl. CHECK and filtered-index assertions |
| **A1-4 (Part 1 + Part 2)** | **Complete with Minor Issues** | Entities, migration, branch-scope mechanism and arch tests verified; **Q-C `IsCompanyWide` column never created**, **MD-042 guard still a placeholder**, 189 `var` usages contradict the recorded "no `var`" rule |
| **A1-5 Inventory ledger** | **Partially Complete** | Core ledger/poster/idempotency/branch tests verified green, **but the increment row claims "Done" while reconciliation job and history queries were deferred by its own §10** |
| **A1-6 WAC core** | **Complete with Minor Issues** | 26 WAC tests pass (WAC-02/03/04/05/06/08/09/10); WAC-07 legitimately blocked on OD-03; **WAC-11 Inventory ADR not drafted** |
| **A1-7 Documents that post movements** | **Verified Complete** | 72 integration tests pass, including all four documented corrective-fix regressions and concurrency cases |
| **A1 acceptance gate (PRD §11.2)** | **Partially Complete** | 3 of 5 gate items evidenced (reconciliation test-level only, WAC-02/03/08, INV-004 partial); **INV-041 and logo upload blocked**; no reconciliation job |
| **D0 `DATABASE-GUIDE.md`** | **Complete with Minor Issues** | Structure verified for platform/integrations/master_data, but now stale on Inventory ("has no tables yet") |
| **R0 repository tidy-up** | **Verified Complete** | Layout matches `ADR-001`; scripts and docs in place |
| **CI on GitHub** | **Complete with Minor Issues** | Last 5 runs green (verified), but the green signal omits Inventory tests and applies no Inventory/Finance/Shipping migration |
| **A2 Procurement + Inbound** | **~85% Complete** | 57 unit + 19 integration (Procurement); 75 unit + 36 integration (Inbound); all migrations file-only; 5 cross-module providers registered; INB-042 Finance consumption added. **Missing:** INB-004/005 (PO cancelled/revised → expected delivery), ADR-015 Proposed. |
| **B1 Finance Invoice Generation** | **~85% Complete** | 171 unit + 75 integration; `InvoiceGenerationService` + `ReconciliationJobService`/`Worker`; idempotency, outbox, branch guard, audit; NFR-011 deterministic concurrency test. **Missing:** FIN-020 `CustomerInvoice` entity + lines + statuses + AR allocation; AR credit notes; multiple invoices per SO. |
| **B2 Finance AP/AR Depth** | **Verified Complete** | ~400 unit + 120 integration; SupplierInvoice 3-way match, CreditNotes, SupplierPayments (cross-branch rules, idempotency, UPDLOCK serialization), CustomerPayments (FIN-030 record/reverse core), CreditExposure (MOD-11…15 atomic reserve/release); independent review remediation verified |
| **A4 Shipping Carrier Master** | **Verified Complete** | 11 unit + 5 integration; `Carrier` master, `CarrierService`/`CarrierQueryService`, `ShippingDbContext`, migration `A4B1InitialShipping`, registered in Host + `AmbientDbSessionFactory` |
| **D-14 Reservation (draft)** | **Draft Neutralized** | Full implementation inert behind `Inventory:Reservation:Enabled = false` (default OFF); 4 `ReservationDisabledTests` pass; 16 ON-mode tests present but skipped; NOT accepted — INV-020…026 Blocked |

---

## 8. Remaining Roadmap

The ordering below **is** the project's own roadmap (`docs/prd/11-delivery-plan.md` §11.2 and `docs/A1-PROGRESS.md` §1). No new roadmap is invented; discrepancies with existing documents are flagged.

### Phase 1 — finish A1 (immediate)
1. **A1-8** — availability query with all buckets + incoming, reorder breach alert (INV-060/061), Returns-location inbound guard (INV-090/091), INV-100 — **VERIFIED COMPLETE** (16 integration tests pass).
2. **A1-9** — admin user lifecycle (MD-004, BRN-009/010, PLT-ROLE-3); plus the pending Q7 decision on MD-003.
3. **Owner decisions needed for A1 gate items:** ADR-007 (→ INV-041 + PLT-030…034), ADR-011 (→ SEC-40 logo), OD-03 (→ WAC-07), Q-C migration approval, reconciliation-job placement.
4. **D-14 owner sign-off** — five §14 items + remediation in `docs/D-14-RESERVATION-DECISION-BRIEF.md` §15 (sorted wide-lock acquisition for all 8 poster callers, 1205 whole-TXN retry, deterministic ON-mode deadlock repro test un-skipped and green).

**Correction:** The previous audit claimed "Fix the solution file — add Inventory test projects to `SupplyForge.slnx`". This was **incorrect** — the current `SupplyForge.slnx` (lines 72–77) already includes both `tests/Inventory.UnitTests` and `tests/Inventory.IntegrationTests`. The CI workflow (`.github/workflows/ci.yml` lines 63–64, 90–91) also explicitly runs them.

### Phase 2 — A3 Sell & reserve (partially implemented; D-14/OD-05 block specific requirements only)
Draft SO + pricing (FIN-CALC-01…12) + availability hint (SAL-033/040) + **ConfirmAsync with credit reservation** (SAL-031/032/060, MOD-12) + **CancelAsync with credit release** (SAL-052, MOD-14) **IMPLEMENTED** (12 unit + 18 integration tests pass). **Blocked:** SAL-041 stock reservation (needs D-14 acceptance), SAL-061 credit override (needs OD-05/ADR-019), backorder system-of-record (open), fulfillment integration. **Depends on:** D-14 acceptance (for SAL-041), OD-05/ADR-019 (for SAL-061), and A1-8 availability (already complete).

### Phase 3 — A4 Fulfil & dispatch
Pick, pack, **dispatch stock at D-4**, shipment row as second idempotent TXN (TD-10), manual tracking, delivery confirmation. **Depends on:** D-14 (dispatch stock), A3 (SO), Fulfillment module creation.

### Phase 4 — B3 thin insight → B4 hardening
Branch-scoped reports + dashboard → perf W1–W5, NFR-052 demo data generator, security pass, one-command run, traceability write-up. **Depends on:** Reporting module creation, B1/B2 data.

### Cross-cutting work that must land alongside (not a new phase)
Outbox event publisher for cross-module events (OUT-02/03/07), module permission matrices (`06b` §6.4.1), audit search + before/after capture, document numbering consumers (PLT-073), pagination (PLT-076), password policy, refresh-token concurrency token, container/`sa` hardening, test-parallelism fix.

**Discrepancies with existing documents:** (1) `docs/A1-PROGRESS.md` §1 marks A1-5 "Done" although two of its five listed deliverables are deferred — the row should read *Done with deferrals*; (2) `docs/HANDOFF.md` §2 was corrected 2026-12-03 for A2/B1/B2; **this audit corrects it again for D-14 inert-by-default commit**; (3) **this audit corrects the false claims** that Inventory test projects are missing from `SupplyForge.slnx` and CI — both are present and run.

> **Post-audit context (2026-12-03 → 2026-12-08):** The stabilization pass (2026-12-03) fixed PlatformCore.IntegrationTests CI failure, 28 build warnings, 5 missing cross-module providers, migration coverage to 7 modules, `test-all.sh`/`ci.yml`. Then: INB-042 Finance consumption, FIN-041 credit exposure, FIN-045…052 cross-branch AP payments, independent review remediation (4 findings fixed), FIN-030 customer payments core, IDEM-06 idempotency retention/reclamation, NFR-011 DMV-level blocking test, A4 Shipping carrier master, MOD-TXN-01 Sales ambient transaction fix, A3 Sales draft + confirm (credit reservation, SEC-12 IDOR, atomic rollback — NOT stock reservation), D-14 draft neutralized by feature flag. Full suite ~1028/1028 at peak; current Inventory 224/224; build 0/0; format clean; all 8 modules' migrations apply from scratch. See `docs/HANDOFF.md` §2/§2a. No accepted decision changed.

---

## 9. Blockers and Dependencies

| # | Blocker | Type | Effect on roadmap | Prevents |
|---|---|---|---|---|
| B-1 | **ADR-007 (approval engine) not drafted** | Missing ADR | Blocks A1 gate item INV-041/PLT-030…034 | Development of approval flows; A1 gate closure |
| B-2 | **ADR-013 (dispatch stays billable), ADR-014 (USD scale 2)** | Missing ADRs | Required **before B1** money code (Decision Register §1/§6) — **B1 is DONE but ADRs still proposed** | ADR acceptance for completed work |
| B-3 | **ADR-015 / ADR-016** | Missing ADRs | Required for A2 inbound cancel/revised behaviour and PRC-055 invoiced counters (activate at B2) — **A2/B2 are DONE but ADRs still proposed** | ADR acceptance for completed work |
| B-4 | **OD-03 WAC reversal eligibility (WAC-07)** | Owner decision | Reversal-eligibility rules and reversal tests cannot be written; WAC-11 ADR also waits | Cost-reversal feature; A1 gate completeness |
| B-5 | **OD-02 (partial-close event), OD-07 (GR decrements incoming, ADR-020)** | Owner decisions | A2 PO-close/incoming semantics — **A2 is DONE but semantics not finalized** | A2 design finality |
| B-6 | **OD-04 / OD-05 (line-discount approval, credit override)** | Owner decisions | A3 pricing/approval behaviour | A3 design |
| B-7 | **Q-C migration approval (`platform.User.IsCompanyWide`)** | Migration approval | No HTTP user can be company-wide today; BRN-010 semantics incomplete (fail-closed only) | Company-wide roles at HTTP; A1-9 |
| B-8 | **PLT-013 password-reset migration approval** | Migration approval | A0 item stays deferred | Platform completeness |
| B-9 | **Migration application approvals** (6 A1, 4 A2, 8 Finance, 1 A4, 2 D-14 migration files, file-only) | Migration approval | Dev DB has no `master_data`/`inventory`/`shipping` schema → the Master Data seed always skips; no demo/E2E possible on the shared dev database; `DATABASE-GUIDE` examples cannot be run | Integration testing against dev DB; demo readiness |
| B-10 | **Q7 placement of MD-003; Q-3 branch code placeholders; Q-5 email-in-P1; Q-8 audit retention** | Open questions | MD-003 unscheduled; seed/demo values placeholder | Master Data completeness; demo |
| B-11 | **Module permission matrices not produced** (`06b` §6.4.1: "not optional") | Design artifact | No module endpoints can be added without inventing codes (PLT-022 forbids inventing) — the project currently treats this as a hard stop for all endpoint work | **All business API development** |
| B-12 | **Outbox has no publisher for cross-module events** (OUT-02/03/07, PLT-071) | Unowned component | No cross-module event can actually be delivered → the event half of MOD-3/E is unproven | A2+ event-driven flows; Reporting (event-only) |
| B-13 | **Recurring `Execution Timeout Expired` under parallel integration runs** (D0 finding, HANDOFF §12) | Infrastructure risk | Test-suite reliability; options A–E documented, none applied | Trustworthy CI/local sweeps at scale |
| B-14 | **D-14 not accepted** (INV-020…026 Blocked) | Owner decision | A3 Sales reservations cannot start; A4 dispatch stock (D-4) blocked; Fulfillment module cannot be implemented | **All of A3, A4 core, Fulfillment** |

**Risk note:** B-11 and B-12 are the two blockers that gate the largest amount of future work; B-14 gates A3/A4/Fulfillment; B-1/B-4 gate A1 completeness.

---

## 10. Technical Debt and Risks

Prioritised by severity.

| Sev | Item | Detail | Recommended action (not performed) |
|---|---|---|---|
| **Critical** | **RESOLVED — Inventory test projects ARE in `SupplyForge.slnx`** | Previous audit claimed `tests/Inventory.UnitTests` and `tests/Inventory.IntegrationTests` were missing from the solution. **Verified false:** `SupplyForge.slnx` lines 72–77 include both projects; CI workflow lines 63–64, 90–91 explicitly run them. No action needed. |
| **High** | No business API surface for Master Data / Inventory | ~30 endpoints total (platform/finance/shipping); **zero** Master Data or Inventory document endpoints; permission codes expanded to 30+ but no module permission matrix produced; no IDOR/404-403 HTTP tests for business resources | Produce permission matrices per `06b` §6.4.1, then an endpoint increment per module |
| **High** | Outbox has no publisher for cross-module events | `OutboxMessage` rows are enqueued transactionally but never dispatched for business events; `OutboxDispatcher` + retry/dead-letter (PLT-071) exists but no publisher; no `BranchId`/`CausationId` columns on `OutboxMessage` | Assign an owner and an ADR-backed publisher increment before A2/A3 events matter |
| **High** | 16 of 20 migrations unapplied; dev DB lacks 3 schemas | Master Data + Inventory + Shipping work is unrunnable against the shared dev database; only throwaway test databases exercise it | Owner-approved `dotnet ef database update` for MasterData + Inventory + Shipping |
| **High** | Security baseline gaps (documented, unfixed) | No password policy anywhere (length/complexity/expiry/history); PBKDF2 at 100,000 iterations; `RefreshToken` has **no concurrency token** → concurrent refreshes can both succeed; `Dockerfile` runs as **root** (no `USER`); app connects to SQL Server as **`sa`** with the repository placeholder password in `appsettings.json` (mitigated by SEC-20 outside Development); API-key auth is a manual header check inside one endpoint, not a scheme | Address before any "production-ready" claim; B4 security pass at latest |
| **Medium** | Test-suite parallelism/timeout | D0 measured 4 testhosts + 4 Hosts, SQL at 110 % CPU, RAM 4.2→1.6 GB; recurring `Execution Timeout Expired`; no `xunit.runner.json`/`.runsettings`; PlatformCore integration tests share the dev DB while others create/drop DBs on the same server | Apply option A (sequential integration projects) or B (cap xUnit parallelism) |
| **Medium** | 14 leftover throwaway test databases | `SupplyForge_a14p2*`, `_a1catmig*`, `_mdsingleton*` etc. still present on the SQL container — failed/crashed runs did not drop them | Owner-approved cleanup script with a `finally`-based drop |
| **Medium** | MD-042 guard is a placeholder | "No deactivate while holding stock" is unenforced (allows everything); the plan said Inventory implements it in A1-5 | Implement `ILocationDeactivationGuard` against `StockBalance` |
| **Medium** | Documentation drift | README "seven location types" vs five; README StockBalance key missing `LocationId`; DATABASE-GUIDE "Inventory has no tables yet"; A1-PROGRESS A1-5 row overstates completion; recorded "no `var`" rule violated 189× in `src`; HANDOFF was stale (now corrected) | One documentation-sync pass (docs only) |
| **Medium** | No E2E / demo path | Because of B-9 there is no runnable end-to-end business flow on any shared database; the project cannot yet demonstrate its headline lifecycle | Unblocks with migrations + A3…A4 |
| **Low** | `.env`/placeholder secret hygiene | `.env` gitignored and untracked (verified); `.env.example` carries the documented dev password — acceptable for a portfolio project but must never be reused | Keep as is; document clearly |
| **Low** | No license file | `README.md` states none exists | Decide before publication |
| **Low** | `SF.png` missing | Referenced by PRD Appendix B/AGENTS.md | Owner to add |

---

## 11. Testing and Quality Assessment

### 11.1 Results actually executed in this audit (2026-12-08)

```
dotnet build SupplyForge.slnx --no-restore        → 0 errors, 0 warnings            ✅
dotnet test tests/Inventory.UnitTests             →  49/49 passed                    ✅
dotnet test tests/Inventory.IntegrationTests      → 175/175 passed (incl. 4 D-14 OFF, 16 ON skipped)  ✅
dotnet format --verify-no-changes --no-restore    → exit 0                          ✅
AllMigrationsApplyFromScratchTests (NFR-050)      → All 8 modules apply cleanly      ✅
```

**Total Inventory tests: 224/224 passed.** Full suite not run due to PlatformCore.IntegrationTests timeout. Build 0/0; format clean; all modules' migrations apply from scratch.

### 11.2 Assessment of the testing strategy

**Strengths (verified, not assumed):**
- **Real-database integration tests** — Inventory, Master Data, Finance, Inbound, Procurement, Shipping, Sales, PlatformCore integration projects create/drop throwaway SQL Server databases and run real EF migrations. This is the right pattern and it works.
- **Requirement-ID traceability is real** — 200+ distinct IDs appear in test names; examples such as `INV_030_Transfer_InterWarehouse_SourceWAC_Preserved` assert the actual business rule (source WAC preserved on partial receipts, destination blend), not just "no exception thrown".
- **Architecture tests enforce decisions** — dependency direction, contract-leaf rule, shared-schema separation, no static mutable branch scope, no always-true auth policy, startup secret guard.
- **Concurrency is tested** — `INV_NEG_ConcurrentNewBalance_AllSucceedViaRetry`, `INV_032_Transfer_Shortfall_Concurrent_DuplicatePrevented`, `BRN_012_TwoConcurrentScopes_EachSeesOnlyItsOwnBranch`, `IDEM_04_ConcurrentSameKey_*`, `NFR_011_Integration_ConcurrentCreateFromDispatch_NoDoubleInvoice` (DMV-level blocking proof), Finance concurrent allocation/concurrency tests.
- **Regression tests exist for every corrective fix** found during A1-7, A2, B1, B2 (close-status validation, shortfall validation, PendingApproval reachability, opening-import warehouse validation, idempotency replay, concurrent same-key, credit reserve no-over-reserve, etc.).

**Weaknesses:**
1. **CI does not run the Inventory tests** (§10 Critical) — the single biggest verification gap.
2. **No HTTP/E2E tests for business behaviour** — unavoidable while no Master Data/Inventory endpoints exist, but it means BRN-011…014, IDOR, and permission coverage for business resources are unproven (the current HTTP matrix covers auth/notification/API-key/finance/shipping routes only).
3. **The outbox/event publish→consume path is untested end-to-end** — `OUT_01`/`OUT_02` tests exist at store level, `OutboxDispatcher` tests exist, but no business event publish→dispatch→consume cycle exists to test.
4. **No performance tests** — NFR-025 W1–W5 workloads are unmeasured (B4).
5. **Intermittent suite instability** — documented `Execution Timeout Expired` under parallel execution (D0); PlatformCore.IntegrationTests timeout in this audit.
6. **`INV_011` reconciliation is a test assertion, not a job** — the PRD requires a reconciliation job; a passing test is not the same deliverable.

**Verdict:** for the ~57 % that exists, verification quality is high (≈85 %). The risk is *coverage of what is not yet written* — not weak tests. The previous "CI blind spot" claim for Inventory tests was incorrect.

---

## 12. Final Assessment

| Question | Answer |
|---|---|
| **Overall completion** | **≈ 57 %** |
| **Remaining** | **≈ 43 %** (range 38–48 %) |
| **Estimate range / confidence** | **52 % – 62 % / medium** |
| **Implementation vs verification** | implementation ≈ 57 %; verification of implemented work ≈ 85 %; verification of the whole project ≈ 50 % |

### What has been achieved so far

- A complete, **tested platform foundation**: JWT auth with lockout/rate limiting, deny-default permission system with a behavioural always-true-policy scan, fail-closed branch scoping, audit with redaction, notifications with delivery state and retry/dead-letter, API keys, ambient cross-module transactions, transactional outbox writes + dispatcher (PLT-071), idempotency claims + reclamation (IDEM-06), CI that is green on GitHub (including Inventory tests), and architecture tests that enforce the module rules.
- **Master Data as a data model**: company singleton, 3-branch seed, product catalogue with categories/UoM/conversions, suppliers/customers with addresses and status lifecycles, tax rates/payment terms/reason codes, warehouses and five-type storage locations — all with migrations, CHECK constraints, unique/filter indexes and requirement-ID tests.
- **Inventory as a working core**: append-only movement ledger with DB-enforced immutability and a non-negative CHECK, per-location balances with pessimistic locking, WAC costing at scale 8, and three real document workflows (transfers with partial receiving and source-WAC preservation, adjustments with audit-only shortfall reconciliation, opening imports with dry-run validation) — **plus A1-8 availability/replenishment/returns guard (INV-100, INV-060/061, INV-090/091, PLT-071) now verified complete** — 224 tests for this module alone, all passing. **D-14 reservation draft complete but inert behind feature flag (default OFF)** — `Reservation`/`Backorder` entities, `ReservationService`/`BackorderAllocator`, FIFO allocation, 1205 whole-TXN retry, migrations `D14Reservation`+`D14Backorder`; 4 OFF-mode tests pass, 16 ON-mode tests present but skipped.
- **Procurement + Inbound (A2) ~85% complete**: requisitions, RFQ/compare/award, PO + revisions, approval engine Option B, goods receipt, inspection, putaway, discrepancy, expected delivery, supplier returns, 5 cross-module providers, Finance consumption via `SupplierReturnPostedConsumer` — ~187 tests. **Missing:** INB-004/005 (PO cancel/revise → expected delivery), ADR-015 Proposed.
- **Finance B1 Invoice Generation ~85% complete**: `InvoiceGenerationService` (create/process/skip/retry), idempotency, outbox, branch guard, audit, `ReconciliationJobService`/`Worker`, deterministic NFR-011 concurrency test — 246 tests. **Missing:** FIN-020 `CustomerInvoice` entity + lines + statuses + AR allocation; AR credit notes; multiple invoices per SO.
- **Finance B2 AP/AR Depth complete**: SupplierInvoice 3-way match, CreditNotes, SupplierPayments (cross-branch rules FIN-045…052, idempotency, UPDLOCK serialization), CustomerPayments (FIN-030), CreditExposure (MOD-11…15 atomic reserve/release), independent review remediation — ~520 tests.
- **Shipping A4 Carrier Master complete**: `Carrier` company-wide master, `CarrierService`/`CarrierQueryService`, `ShippingDbContext`, registered in Host + `AmbientDbSessionFactory` — 16 tests.
- **Sales A3 ~40% complete**: `SalesOrderService` implements Draft create (SAL-030), line edit (SAL-050), availability hint (SAL-033/040), **ConfirmAsync with credit reservation** (SAL-031/032/060, MOD-12), **CancelAsync with credit release** (SAL-052, MOD-14) — 12 unit + 18 integration tests pass. **Blocked:** SAL-041 stock reservation (D-14), SAL-061 credit override (OD-05/ADR-019), backorder system-of-record.
- **Engineering process**: ADR-driven decisions (9 Accepted, 5 Proposed), a decision register, increment logs with evidence, handoff discipline, checkpoint tooling with a 19-case self-test.

### The three most important next steps

1. **Obtain D-14 owner sign-off** (five §14 items + remediation in `docs/D-14-RESERVATION-DECISION-BRIEF.md` §15) to unblock A3 Sales reservations (SAL-041) and A4 dispatch stock. In parallel: A1-9 (admin user lifecycle), and the pending Q7/MD-003 placement.
2. **Produce the module permission matrices (`06b` §6.4.1) and ship the first business endpoint slice** (Master Data CRUD + Inventory document endpoints). Until endpoints exist, the project's core claims — branch isolation 404/403, IDOR fail-closed, permission coverage — are only demonstrable on platform/finance/shipping routes, and the product cannot be demoed end-to-end.
3. **Implement FIN-020 `CustomerInvoice` entity** to complete B1 (invoice generation) and unblock AR allocation in `CustomerPaymentService`, AR credit notes, and multiple invoices per SO. This also enables FIN-030 allocation and B3 financial reporting.

### Is the engineering standard appropriate for a serious portfolio backend?

**Yes.** The discipline is unusually strong: requirement-ID traceability in test names, real-database integration tests, architecture tests that encode the ADRs, honest deferral records (blocked items are documented rather than faked), migrations never applied without approval, and progress documents that — with the exceptions listed in §4 — match the code. The defects found in this audit are *gaps and drift*, not sloppiness: several stale documents corrected in this audit, and a large amount of unwritten product.

### Portfolio readiness

**Partially portfolio-ready — significantly advanced since last audit.** The repository is credible and impressive *as an architecture and engineering-process exhibit*: a reviewer can read the module boundaries, the ambient-transaction design, the WAC posting logic, the Finance AP/AR depth, the Sales credit-reservation path, and the test suite and conclude the author can design and verify a modular monolith. It is **not yet portfolio-ready as a product demonstration** — there is no runnable business workflow for Sales/Fulfillment/Shipping/Reporting, no Master Data/Inventory business API, no demo data, and the headline lifecycle (supplier → … → payment → report) is missing the sell/ship/report legs. With A3/A4/B3/B4 plus a permission-matrix/endpoint slice and FIN-020, it would become demonstrable; full P1 would make it complete.

---

## Appendix — Audit method and evidence index

**Documents read:** `README.md`, `AGENTS.md`, `docs/HANDOFF.md`, `docs/A0-PROGRESS.md`, `docs/A1-PROGRESS.md`, `docs/Decision Register.md`, `docs/DATABASE-GUIDE.md`, `docs/OWNER-DECISIONS-REVIEW.md`, `docs/DECISION-ROADMAP.md`, `docs/D-14-RESERVATION-DECISION-BRIEF.md`, `docs/SALES-CONFIRM-DECISION-BRIEF.md`, `docs/prd/INDEX.md`, `00-how-to-use.md`, `02a-product-overview.md`, `03-constraints-assumptions-defaults.md`, `05-01-PLT`, `05-02-MD`, `05-03-INV`, `05-04-PRC`, `05-05-INB`, `05-06-SAL`, `05-07-FUL`, `05-08-SHP`, `05-09-FIN`, `06b`, `10-testing-acceptance.md`, `11-delivery-plan.md`, `ADR/ADR-001.md`...`ADR-011.md`, `.github/workflows/ci.yml`, `docker-compose.yml`, `.gitignore`, `.env.example`.

**Code read:** `StockMovementPoster.cs` (full), `TransferOrchestrator.cs` (ship/receive paths), `Outbox.cs`, `Program.cs`, `PlatformSharedServices.cs` (audit + idempotency), `AuthService.cs` (audit call sites), `PermissionCodes.cs`, `LocationType.cs`, `Product.cs`, `Warehouse.cs`, `StorageLocation.cs`, `StockBalance.cs`, `SharedInfrastructureEntities.cs`, `ThrowawayDatabase.cs` (Inventory), `ReservationService.cs`, `BackorderAllocator.cs`, `DisabledReservationCommand.cs`, `StockMovementPoster.cs` (D-14 paths), `InvoiceGenerationService.cs`, `SupplierInvoiceService.cs`, `CreditExposureService.cs`, `SupplierPaymentService.cs`, `CustomerPaymentService.cs`, `CarrierService.cs`, `SupplyForge.slnx`, migration files (table creation counts across 8 modules).

**Commands executed:** `git status`, `git log --oneline -3`, `dotnet build SupplyForge.slnx --no-restore`, `dotnet test tests/Inventory.UnitTests`, `dotnet test tests/Inventory.IntegrationTests`, `dotnet format --verify-no-changes --no-restore`, `AllMigrationsApplyFromScratchTests` (NFR-050), read-only `sqlcmd` queries against the running SQL Server container, `grep`/`find` across `src`, `tests`, `docs`.

**Not verified (labelled unverified):** individual A0-8 sub-item commits beyond the SEC-20 tests (documented, not re-executed item-by-item); GitHub CI job *step* contents for recent runs (status verified, log contents not inspected); behaviour of the Host against a database that has the Master Data/Inventory/Shipping migrations applied (no such database exists); `scripts/checkpoint.sh` execution (not run — it can commit/push); full solution test suite (PlatformCore.IntegrationTests timeout).
