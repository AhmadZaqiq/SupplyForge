# NEXT-SLICE-PROPOSAL — discovery step (no code)

**SUPERSEDED** by `docs/NEXT-SLICE-PROPOSAL-2.md` (2026-12-16). This document describes the
pre-migration state (D-14 OFF, FIN-020 CustomerInvoice missing, FIN-HTTP incomplete,
migrations file-only). All of those states have changed; see `docs/HANDOFF.md` §2 for current
state and `docs/NEXT-SLICE-PROPOSAL-2.md` for the current next-slice proposal.

Prepared 2026-12-10 on branch `fix/d14-inert-by-default` @ `7370cc6`
(= `origin/fix/d14-inert-by-default`, clean tree, `Active agent: none`).
This file is the only intended write of this step (plus HANDOFF §2 refresh).
**No implementation is approved by this document. Wait for owner approval.**

## How this was verified (files read)

- `docs/HANDOFF.md` §2 (lines 17–74), `docs/Decision Register.md` (full),
  `git status` / `git log --oneline -5` / `git ls-remote`.
- PRD: `INDEX.md`, `00-how-to-use.md`, Core set (`03`, `04a`, `04b`, `04c`,
  `06a`, `02b`), plus candidate sections `05-11` (RPT, full),
  `05-01` (PLT, full), `05-03` lines 1–45 (INV-001…027), `05-06` lines 1–40
  (SAL), `08` lines 40–85 (NFR-030…071).
- `docs/DECISION-ROADMAP.md` (full), `docs/OWNER-DECISIONS-REVIEW.md`
  §2/§2a (lines 81–150), B-12/OD-05 detail (189–215), §4 traceability rows
  PLT (291–350), INV (348–417), RPT (554–565), NFR (610–650); matrix rows
  were **verified against src/tests, not trusted** (three rows overstate —
  see notes under the table).
- Source spot-reads: `OutboxEventEnvelope.cs`, `IOutbox.cs`,
  `IAuditWriter.cs`, `PlatformSharedServices.cs:40-90` (audit writer),
  `PlatformCoreDbContext.cs:120-160` (AuditLog model),
  `AvailabilityCalculator.cs` (full), `StockMovementHistoryService.cs`
  (full), `StockReconciliationService.cs` (full), `SalesOrderService.cs`
  Confirm/Cancel (284–400), `PurchaseOrderService.cs` Send (200–260),
  `AvailabilityResultDto.cs`, `ApiRoutes.cs`, `SupplyForgeAuthorization.cs`
  (12–42), `.github/workflows/ci.yml` (full step list).

> **Stale-handoff note (not a blocker):** HANDOFF §2 lines 23–26/61 still say
> "TEST-HYGIENE-1 uncommitted / owner reviews and commits"; git shows it
> committed+pushed (`03c56e8`, `7370cc6`). Fixed in this step's §2 refresh.

---

## 1. Candidate evaluation

Blocker vocabulary: PRD `00` rule 3 (NEEDS OWNER APPROVAL / proposed ADR /
OD-n / Open-PO without default), `OWNER-DECISIONS-REVIEW.md` §2a classes
A (blocks all A3) / B (blocks named reqs) / C (HTTP only) / D (default OK),
`DECISION-ROADMAP.md`. Sizes are rough.

### A. B3 Reporting foundation — RPT-001/002/003/004/006/010/020 (P1B)

| Aspect | Finding |
|---|---|
| Evidence now | `src/Modules/Reporting/` contains **only `.gitkeep`**; no projects, no DbContext, not in `SupplyForge.slnx`, zero RPT tests. |
| Events published today (8 `EnqueueAsync` sites) | `PurchaseOrderSent` (`PurchaseOrderService.cs:240`), `RequisitionSubmitted`, `RfqSent`, `DiscrepancyRecorded`, `GoodsReceived` (`GoodsReceiptService.cs:327`), `InspectionCompleted`, `SupplierReturnPosted`, `StockBelowReorderPoint` (`ReplenishmentService.cs:75`). |
| Consumers today | Exactly 2, both in Host: `SupplierReturnPostedConsumer`, `ShipmentDispatchedConsumer` (the latter has **no publisher** — Fulfillment is empty, see D). |
| Missing for RPT-020 (stock level/value) | **No stock-movement/balance event exists at all.** §4.4 catalog has no movement event; Reporting is E-only (MOD-6) and must never read Inventory tables, so RPT-020 needs a **new publisher event** added inside Inventory's `StockMovementPoster` (same-TXN outbox; payload qty/`UnitCost` — `StockMovement.cs:11-12` — product/warehouse/location/branch). Adding a non-catalogued event is a design addition the owner should explicitly bless (Open question 3). |
| Missing for RPT-006 (FIN-037 failure counts) | Finance publishes **no outbox events** (`InvoiceGenerationService.cs:32,59` injects `IOutbox`, never calls `EnqueueAsync`; `InvoiceGenerationCreated/AwaitingInvoice` are audit-action strings only, lines 126/216). Publisher additions needed in Finance. |
| Missing for RPT-010 (exec dashboard) | `PurchaseOrderApproved` event: approve transition itself is ADR-007-blocked (`PurchaseOrderService.cs:20` comment; only Draft→`Sent` exists). `SalesOrderConfirmed` outbox: missing (audit string only, `SalesOrderService.cs:374`) — fixable unblocked. Late shipments: Fulfillment empty (D-14). Overdue AR: `CustomerInvoice` = FIN-020 blocked. AP-due: no AP invoice/payment events published. |
| Blocker status | **Not owner-decision-blocked for a foundation subset** (`DECISION-ROADMAP.md` §4: "blocked by prerequisite data, not by an owner decision"), but full RPT-010/020/006 are blocked by missing publisher events, two of which chain to ADR-007/D-14/FIN-020. Roadmap sequences B3 **last**, after B1/B2 data. |
| Size / risk / migration | Large: 3 new projects + DbContext + read-model migration (file-only, owner approval) + consumers + query/CSV services + publisher changes in Inventory/Finance hot paths. Risk medium-high (new module; event payloads become contracts per ADR-002 consumer-owned DTOs). |

### B. Platform leftovers (P1A)

| Req | Evidence in src/tests | Blocker | Size / migration |
|---|---|---|---|
| PLT-041 searchable | **No read path exists.** `AuditLogs` is written only (`PlatformSharedServices.cs:56`); zero query usages in src. Matrix row "Complete — audit write path separate" overstates (searchable ≠ writable). | None. Q-8 retention (SEC-31) does not gate searching. | Small; no migration (table+indexes on `OccurredAt`/`EntityType` exist, `PlatformCoreDbContext.cs:135-136`). |
| PLT-045 audit query respects BRN | Missing with PLT-041 (no query API). Pattern to mirror: `StockMovementHistoryService.cs:43-54` (branch guard + accessible-branch restriction). | None at service layer. HTTP leg needs a permission code — mechanical catalogue addition following `platform.notification.read` (`PermissionCodes.cs:14`) + seed (`PlatformCatalogueSeed`) + policy pattern (`SupplyForgeAuthorization.cs:23`). B-12 formally covers Inbound/Finance HTTP, not PlatformCore HTTP (auth/notifications/outbox endpoints already exist). | Included in recommendation inc. 3. |
| PLT-043 before/after capture | Partial: `DetailsJson` is free-form per caller; no changed-field map helper; many callers pass `null` (`ReservationService.cs:152`, `AdjustmentOrchestrator.cs:190`, `InvoiceGenerationService.cs:130`…). Redaction leg is done (`SensitiveDataRedactor`, PLT-044 tests exist). | None. Full retrofit = ~25 writer call sites across modules — scope incrementally. | Small for helper + PlatformCore paths; no migration. |
| PLT-040 correlation leg | Writer never sets `CorrelationId` (column exists `SharedInfrastructureEntities.cs:20`; `WriteAsync` signature has no correlation/source param). Ambient `ICorrelationIdProvider` already exists in Shared (used by Inventory/Finance) → fixable without signature changes. | None. | Tiny; no migration. |
| PLT-076 pagination | Partial: only Inventory history (`StockMovementHistoryService.cs:11-12,70-71`) and `OutboxQuery.Take` are paged. No shared `PagedResult` type exists anywhere; Host list endpoints (e.g. notifications) unpaged. | None, but unbounded scope if read as "all lists". Scope to the new audit search (+ note remainder). | Small when scoped. |
| PLT-070 outbox/idempotent consumers | Complete (`OutboxDispatcher`, inbox dedupe, 2 consumers; Decision Register 2026-12-06 OUT matrix). | — | — |
| PLT-072 optimistic concurrency | Implemented: `IsRowVersion()` on Inventory entities (`InventoryDbContext.cs:88…258`), `DbUpdateConcurrencyException` test `WarehouseLocationTests.cs:461`. | — | — |
| PLT-074 consistent errors | Implemented: `CorrelationAndProblemDetailsMiddleware.cs:55` (machine extensions + correlationId). No PLT_074-named tests (evidence gap only). | — | — |
| OUT-05 schema version | Partial: `Version` field exists (`OutboxEntities.cs:11`, envelope `OutboxEventEnvelope.cs:12`, `IOutbox.EnqueueAsync(version)`). Additive tolerance is by consumer convention; no v→v+1 breaking-change test. | None. | Test-only add-on if desired. |

### C. Inventory leftovers (P1A)

| Req | Evidence | Blocker | Size / migration |
|---|---|---|---|
| INV-003 eligible locations | Implemented: `AvailabilityCalculator.cs:56-67` — only active unblocked Storage is eligible; Quarantine/Returns/blocked excluded from available; Receiving/Staging excluded (not double-subtracted, per INV-002). Tests named INV_100 not INV_003 (`AvailabilityQueryTests.cs:221,296,361`). | None — evidence/naming gap only. | Test-only, tiny. |
| INV-004 invariant | Partial: poster enforces on-hand ≥ 0; calculator computes `available = eligible − reserved` (`AvailabilityCalculator.cs:71`) with no guard — under D-14-off reserved is always 0 today, so the negative-available leg is **unevidencable until D-14**. Double-reserve leg likewise D-14. | D-14 (reservation legs); rest done. | — |
| INV-011 reconciliation job | Service **complete** + 7 named tests (`StockReconciliationTests.cs:96-162`), DI-registered (`ServiceCollectionExtensions.cs:379-381`). **Periodic job missing**: no Host worker calls `ReconcileAsync` (contrast FIN-039 `ReconciliationWorker`). | None (no HTTP required by INV-011). | Small: one worker mirroring `ReconciliationWorker`; no migration. Low visibility. |
| INV-013 history queries | **Complete at service layer**: filters product/warehouse/location/source-doc/period/branch + paging, 12 named tests (`StockMovementHistoryTests.cs:99-290`). Lot filter absent = correct (lots P2, Q-7 Resolved). | HTTP exposure would need the B-12-class permission-matrix decision (B-12 formally names Inbound/Finance; Inventory HTTP is equally unexposed — only PlatformCore endpoints exist in Host). | Service done; HTTP = owner decision. |

### D. Sales leftovers (P1A)

| Req | Evidence | Blocker | Size / migration |
|---|---|---|---|
| SAL-042 short-line (backorder/ship-partial/cancel) | Zero code/tests (no `SAL_042` anywhere). Presupposes per-line reservation result from SAL-041. | **D-14** (roadmap D1 unlocks SAL-041/044). | Blocked. |
| SAL-044 warehouse selection | Zero code; no `DefaultWarehouse` symbol anywhere in src; no warehouse-selection logic in `SalesOrderService` (CreateDraft/UpdateDraftLines/Confirm/Cancel only). "Best availability" rule needs reservation context. | **D-14**. | Blocked. |
| SAL-051 post-picking cancel needs warehouse confirmation | Zero code; picking does not exist — `src/Modules/Fulfillment/` is **empty** (no .cs files); only a doc comment references SAL-050 (`SalesOrderService.cs:183`). | **D-14 → Fulfillment module** (roadmap D1→D2). | Blocked. |

### E. NFR items (P1A)

| Req | Evidence | Blocker / gap |
|---|---|---|
| NFR-040 arch tests | 22 tests / 6 files (`DependencyDirectionTests`, `Mod1aSharedInterfaceTests`, `BranchScopeArchitectureTests`, `EndpointAuthorizationCoverageTests`, …). | Complete (matrix agrees). |
| NFR-041 unit+integration per module | Every built module has both layers; Reporting/Fulfillment have none because they have no code. | Complete for built modules. |
| NFR-042 format/analyzers in CI | **Matrix overstates**: `.github/workflows/ci.yml` has **no format step** (build at :35, tests, container start/stop only); `scripts/test-all.sh` also has no format step. | Unblocked micro-fix: add `dotnet format --verify-no-changes`. |
| NFR-045 ADR-006 API conformance | `/api/v1` (`ApiRoutes.cs:4`), ProblemDetails+correlation, auth policies all present. Paging partial (= PLT-076). Host reads no `Idempotency-Key` header (service-layer keys only; current endpoints create no money/stock docs). | Partial via PLT-076. |
| NFR-061 CI build/test/format/container | Build+test yes; **format no; Host container build no** (`Dockerfile` exists, never built in CI). Triggers: push to `main` + PRs only. | Unblocked micro-fix. |
| NFR-062 README/runbook/OpenAPI | `README.md` + generated OpenAPI (`Program.cs:18,43`) exist; **no runbook/architecture-overview doc found**. | Unblocked docs micro-fix. |

### F. Other zero-evidence / discrepancy finds

1. **MOD-3 gaps (unblocked, small):** `SalesOrderConfirmed`/`SalesOrderCancelled`
   are required §4.4 outbox events but Confirm/Cancel only audit
   (`SalesOrderService.cs:374,458`); Finance `IOutbox` is injected-unused.
   Publishing them in the existing TXNs is unblocked — value mainly as B3
   prerequisites (Finance MOD-18 consumer and Reporting would subscribe later).
2. **INV-081 matrix overstates:** row claims "stock value by warehouse/
   category/date — Complete", but no valuation query exists in Inventory src
   (grep `StockValue|Valuation` = 0 hits outside `ProductCost` internals;
   `AvailabilityResultDto` carries quantities only). Needs owner/matrix
   correction or a small Inventory query slice (Inventory reads own tables —
   allowed; RPT-020 remains the Reporting-owned read model).
3. **Matrix overstatements to correct whichever slice goes next:** PLT-041
   (§B), NFR-042, NFR-061, INV-081 above. `docs/OWNER-DECISIONS-REVIEW.md`
   §4 is a companion doc (never overrides PRD per §1.1) — correction is
   docs-only.
4. **INB-043** (rejection rates → supplier reporting): Missing, explicitly
   B3-deferred (review §0) — folds into candidate A, not standalone.

---

## 2. RECOMMENDATION — AUDIT-READ-1 (PLT-041/045/043 + PLT-076 scoped)

**Why:** the only P1A candidate that is simultaneously (a) fully unblocked
— no OD-n, no proposed ADR, no B-12 dependency at service layer, no
migration; (b) zero production read code today, so the delta is pure
addition in the module that already owns the table (PlatformCore owns
`AuditLog`, MOD-1 clean); (c) closes a falsely-"Complete" matrix row
(PLT-041/045) with visible compliance value — audit that cannot be searched
or branch-safely displayed is audit that cannot be used in an incident or
review; (d) small and low-risk — no hot paths, no cross-module writes, no
event-contract invention. B3 (candidate A) is the natural **next-next**
slice once Open question 3 (publisher events) is answered; the roadmap
already sequences it after B1/B2 data exists.

### Increment 1 — AUDIT-READ-1a: branch-scoped audit search service (PLT-041, PLT-045, PLT-076-scoped)

- Requirements: **PLT-041** (searchable by entity, user, action, date,
  branch), **PLT-045** (BRN scope; company-wide sees cross-branch),
  **PLT-076** for this list only (Skip/Take clamp + total count, mirroring
  `StockMovementHistoryService` defaults 100/1000).
- Create: `src/Modules/PlatformCore/SupplyForge.PlatformCore.Contracts/Security/IAuditQuery.cs`
  (query/filter/result DTOs, leaf contract per ADR-001).
- Create: `src/Modules/PlatformCore/SupplyForge.PlatformCore.Infrastructure/Services/AuditQueryService.cs`
  (reads `PlatformCoreDbContext.AuditLogs`, `AsNoTracking`; branch
  restriction via `ICurrentBranchScope` + `IBranchGuard` exactly as
  `StockMovementHistoryService.cs:43-54`; caller-supplied `BranchId`
  validated, never trusted).
- Change: `src/Host/SupplyForge.Host/ServiceCollectionExtensions.cs`
  (register `IAuditQuery`, next to `PlatformSharedServices` ~line 122).
- Tests (`tests/PlatformCore.IntegrationTests/AuditQueryTests.cs`, real SQL):
  `PLT_041_Search_FiltersByEntityUserActionDateRange`,
  `PLT_041_Search_CombinedFilters_ReturnsMatchingRowsOnly`,
  `PLT_045_Search_ExcludesForeignBranchRows`,
  `PLT_045_Search_CompanyWideScope_SeesAllBranches`,
  `PLT_045_Search_CallerSuppliedForeignBranch_Rejected`,
  `PLT_076_Search_PaginationClampAndTotalCount`.
- Migration: **none** (indexes on `OccurredAt`/`EntityType` exist;
  a composite `(BranchId, OccurredAt)` index is an optional file-only
  follow-up needing separate owner approval — not in this increment).
- Verify: `dotnet build` · `dotnet format SupplyForge.slnx --verify-no-changes`
  · `dotnet test tests/PlatformCore.IntegrationTests --filter "FullyQualifiedName~AuditQuery"`
  · `scripts/cleanup-throwaway-dbs.sh` dry-run COUNT before/after.

### Increment 2 — AUDIT-READ-1b: capture completion (PLT-043 helper + PLT-040 correlation leg)

- Requirements: **PLT-043** (changed-field map: field → old/new; status
  old/new + reason), **PLT-040** correlation leg (`CorrelationId` actually
  populated), PLT-044 redaction already applies downstream (unchanged).
- Change: `PlatformSharedServices.WriteAsync` — set `CorrelationId` from
  the existing ambient `ICorrelationIdProvider` (Shared; already used by
  Inventory/Finance). **No signature change, no caller changes.**
- Create: `src/Shared/SupplyForge.Shared/Auditing/AuditChangeMap.cs`
  (small builder serializing the PLT-043 map; status-change shape included).
- Change: adopt the helper in PlatformCore's own audit paths
  (auth/user/role updates in `AuthService`/`UserService` where they write
  audit today). Other modules' ~25 call sites adopt incrementally —
  documented follow-up, **not** a big-bang retrofit in this slice.
- Tests: `PLT_040_AuditRow_CarriesAmbientCorrelationId`,
  `PLT_043_ChangedFieldMap_SerializesOldAndNewValues`,
  `PLT_043_StatusChangeMap_IncludesReason` (PlatformCore integration/unit).
- Migration: **none** (`DetailsJson`/`CorrelationId` columns exist).
- Verify: build · format · `dotnet test tests/PlatformCore.IntegrationTests --filter "FullyQualifiedName~PLT_04"`
  · full `scripts/test-all.sh` at slice end.

### Increment 3 — AUDIT-READ-1c: HTTP exposure (PLT-045 endpoint leg, PLT-022)

- Requirements: **PLT-045** (query API respects BRN scope — service already
  enforces; endpoint declares permission), **PLT-022** (deny-by-default
  endpoint metadata). B-12 does not apply (PlatformCore HTTP precedents:
  `OutboxEndpoints`, `NotificationEndpoints`).
- Change: `PermissionCodes.cs` add `PlatformAuditRead = "platform.audit.read"`
  (naming follows `platform.notification.read`); seed row in
  `PlatformCatalogueSeed.cs`; policy constant in
  `SupplyForgeAuthorization.cs` (pattern lines 23–31); route in
  `ApiRoutes.cs` (`GET /api/v1/audit`).
- Create: `src/Host/SupplyForge.Host/Endpoints/AuditEndpoints.cs`
  (thin: bind filter → `IAuditQuery` → DTOs; `.RequireAuthorization(audit-read policy)`).
- Tests: `PLT_045_Http_AuditSearch_WithoutPermission_IsDenied`,
  `PLT_041_Http_AuditSearch_ReturnsBranchScopedRows`.
- Migration: **none** (catalogue seed is code, applied like other rows).
- Verify: build · format · PlatformCore integration filter · full
  `scripts/test-all.sh` exit 0 · cleanup dry-run COUNT unchanged.

**Slice totals:** ~7 files created/changed, ~6–10 tests, zero migrations,
zero production behavior change to existing write paths (increment 2 only
populates an existing column + new helper). No `src/` changes outside
PlatformCore + Shared helper + Host wiring.

*Runner-up if owner prefers product-visible over platform-visible: B3
foundation scoped to existing events only (Reporting module skeleton +
`GoodsReceived`/`InspectionCompleted` consumers + RPT-001/002/003 query +
RPT-004 CSV), explicitly deferring RPT-006/010/020 until Open question 3
publisher events are approved. Larger, needs a migration (file-only).*

---

## 3. Owner decisions needed to unblock the larger chain (one line each)

| # | Decision | Recommendation |
|---|---|---|
| 1 | **ADR-007** approval engine (Option B: per-document states + role checks, code-constant thresholds, single `perm:approval.approve`) | Accept Option B — unblocks INV-041, BRN-020…023, PRC-003, PLT-030…034 P1A subset. |
| 2 | **ADR-011** (SEC-40 narrowed to logo; SEC-50/INT-005 → P2 waiver) | Accept as drafted — closes A0/A1 gate item at low cost. |
| 3 | **ADR-013** dispatch remains billable (correct via credit note, no auto-skip) | Accept — already the coded B1/FIN-029a policy; recording it removes a gate. |
| 4 | **ADR-014** base currency USD scale 2 (record TD-1/Q-1 default in force) | Accept — money code already runs on this default; formalizes it before B2 sign-off. |
| 5 | **ADR-015** PO cancel/revise → Inbound (cancel iff nothing received; revise clamped to received) | Accept — A2 correctness for expected deliveries (INB-004/005). |
| 6 | **ADR-016** PRC-055 invoiced counters dormant until B2, Finance increments | Accept now (dormant, zero code impact today) to remove a future B2 gate. |
| 7 | **D-14 §14** reservation design — five sign-offs (sorted wide locks, 1205 whole-TXN retry, deterministic deadlock repro, …) | Approve §14 items → DONE items in the brief; until then INV-020…026/SAL-041/042/044/051 and Fulfillment stay blocked. Largest single unlock. |
| 8 | **OD-05 / ADR-019** credit override contract | Option (c): `finance.credit.override` permission + reason + audit, validated by the Finance contract — unblocks SAL-061 without weakening fail-closed TD-3. |
| 9 | **Q-E** null branch scope: fail closed for normal requests; seed/migration retains system access | Adopt exactly that split (matches current background-job practice) — unblocks BRN-001…014 sign-off and seeding. |
| 10 | **B-12** HTTP endpoints for Inbound/Finance (permission matrix) | Option (a) with matrix as part of the decision, minimum GR + supplier-return paths — makes A2/B1/B2 reachable and HTTP-testable. |

(Also open, not chain-blocking today: OD-02/ADR-017 PO-closed event,
OD-03/ADR-018 WAC late-reversal, OD-04 line-discount detail, OD-07/ADR-020
GR incoming decrement, FIN-020 brief in `OWNER-DECISIONS-REVIEW.md` §7.)

---

## 4. Open questions (one at a time, most important first)

1. **Approve AUDIT-READ-1 as the next slice** — including the new permission
   code `platform.audit.read` and the HTTP endpoint in increment 3 — or
   keep it service-layer-only (like Inventory/Finance today) and defer HTTP?
2. **B3 prerequisites:** approve publisher-side event additions — a stock
   movement event in Inventory's poster (not in the §4.4 catalog) and
   Finance `InvoiceIssued`/`PaymentReceived` publication — so RPT-006/020
   can be built E-only as MOD-6 requires? (Determines whether B3 follows
   AUDIT-READ-1 immediately.)
3. **INV-011 periodic job:** OK to add a Host `StockReconciliationWorker`
   (mirroring FIN-039's `ReconciliationWorker`, e.g. hourly sweep, results
   logged only)? Small standalone slice; no migration.
4. **CI micro-fix:** approve adding `dotnet format --verify-no-changes` and
   a Host `docker build` step to `.github/workflows/ci.yml` (closes the
   real NFR-042/NFR-061 gaps) as an anytime tiny change?
5. **Traceability corrections:** should the next docs touch fix the four
   overstated matrix rows (PLT-041, INV-081, NFR-042, NFR-061) in
   `OWNER-DECISIONS-REVIEW.md` §4, or leave them until each area is next
   implemented?
6. **INV-081:** was a stock-valuation query ever intended in Inventory
   (matrix says Complete; no code found), or is the row simply wrong and
   should be corrected to Missing under B3/RPT-020?
