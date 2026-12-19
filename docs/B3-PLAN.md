# B3 Reporting — Implementation Plan (P1B)

**Status:** Planning only — no code changes. Awaiting owner approval before implementation.
**Branch:** `fix/d14-inert-by-default` (HEAD `21d0aff`, tree clean).
**Source authority:** PRD §5.11 (`docs/prd/05-11-reporting-RPT.md`), §8 (`08-non-functional.md`), §11 (`11-delivery-plan.md`), §4.4 event catalog (`04b-credit-contracts-and-events.md`), §4.1 module map (`04a-module-map-and-rules.md`), decision baseline `.kilo/plans/B3-LAST-BLOCKERS.md`.

This plan canonicalizes owner decisions D1–D5 from `.kilo/plans/B3-LAST-BLOCKERS.md`. No implementation performed. No existing files modified.

---

## 1. Decision Baseline (D1–D5)

All five decisions below are **pending owner approval**. The plan cannot be implemented until all five are decided.

| # | Decision | Options | Recommendation | Affected requirements |
|---|----------|---------|----------------|----------------------|
| D1 | Stock snapshot strategy | (a) `StockSnapshotPosted` v1 + Inventory publisher; (b) Empty DB + future movements only | (a) — only correct day-1 stock | RPT-020, INV-081 |
| D2 | `InvoiceGenerationFailed` v1 publisher | (a) Add `EnqueueAsync` in `MarkGenerationFailedAsync`; (b) Defer RPT-006 | (a) — error trimmed to 500 chars | RPT-006, NFR-030 P1B |
| D3 | RPT-010 scope | (a) All 8 metrics; (b) Stock value (warehouse-level only) + failure count; (c) Defer all | (b) — formulas undefined in PRD | RPT-010 |
| D4 | Reporting HTTP + permissions | (a) Endpoints + permission codes + branch scope for RPT-003/RPT-004 CSV; (b) Defer all to post-P1B | Must choose — RPT-004 is P1B | RPT-002, RPT-003, RPT-004 |
| D5 | INB-043 scope | (a) Include in B3 with `InspectionCompleted` v2; (b) Keep deferred beyond B3 | (b) — P1A per PRD, not in B3 plan | INB-043 |

No implementation starts until D1–D5 are decided. The plan below assumes D1(a), D2(a), D3(b), D4(b pending clarification), D5(b).

---

## 2. Requirement Traceability (P1B only)

### Included (P1B) — conditional on D1–D4

| ID | Priority | Statement (abbreviated) | Source | Condition |
|----|----------|-------------------------|--------|-----------|
| RPT-001 | P1B | Reports from Reporting read models; show last-updated time. | PRD §5.11 | None |
| RPT-002 | P1B | Respect permissions and branch scope. | PRD §5.11 | D4: service-level scope without endpoints; endpoints need permission codes |
| RPT-003 | P1B | Filter period, warehouse, category, supplier, customer; drill to source docs within scope. | PRD §5.11 | Period/warehouse/customer via identifiers only; category NOT implementable (no CategoryId in events, MOD-1 forbids MasterData reads); supplier needs `InspectionCompleted` v2 — deferred unless owner approves |
| RPT-004 | P1B | CSV export same scope; PDF export P2. | PRD §5.11 | D4(a) required — no CSV without an HTTP endpoint |
| RPT-006 | P1B | Ops dashboard includes invoice-generation failure counts (FIN-037). | PRD §5.11 | D2(a) required |
| RPT-010 | P1B | Thin executive dashboard: stock value, open PO/SO value, sales period, late shipments, overdue AR, AP due, open alerts. Gross margin P2. | PRD §5.11 | D3(b): stock value (warehouse-level) + failure count only; all other metrics excluded |
| RPT-020 | P1B | Stock level/value by warehouse/category; movement history. Aging/slow/ABC P2. | PRD §5.11 | D1(a): warehouse-level stock value + quantity; category NOT implementable |

### Explicitly excluded (P2/P3 or deferred beyond B3)

| ID | Priority | Disposition | Justification |
|----|----------|-------------|---------------|
| RPT-005 | P2 | Excluded | Saved/scheduled reports — P2 |
| RPT-030–041 | P2 | Excluded | Sales/procurement suites — P2 |
| RPT-004 PDF export | P2 | Excluded | PDF export explicitly P2 |
| RPT-010: open PO/SO value, sales period, late shipments, overdue AR, AP due, open alerts | P1B listed | Excluded | D3(b) — formulas undefined in PRD; requires cross-module data not available via events |
| RPT-010 gross margin | P2 | Excluded | Gross margin P2 per PRD |
| RPT-020 category-level stock value | P1B listed | Excluded | No CategoryId in events; MOD-1 forbids Reading MasterData tables |
| RPT-020 aging/slow/ABC | P2 | Excluded | P2 per PRD |
| RPT-050–060 | P2 | Excluded | Fulfillment/shipping KPIs — P2 |
| AI (§5.12) | P2/P3 | Excluded | Not in P1 |
| INB-043 | P1A | Deferred beyond B3 | D5(b) — P1A per PRD line 53 and Decision Register line 113; not in B3 delivery plan §11.2 |
| Historical backfill | n/a | Excluded | Read models start empty from deployment; backfill is a separate owner decision |

### Cross-cutting dependencies (not scope, but inform plan)

| ID | Relevance to B3 |
|----|-----------------|
| MOD-6 | Reporting is event-only, owns no operational writes. Enforced by `ArchitectureTests`. |
| MOD-1 | No module reads another module's tables. Reporting reads outbox events (E edge) only. |
| NFR-025 W5 | Thin exec dashboard p95 < 2 s on read models. Applies to RPT-010. |
| NFR-030 P1B | Invoice-gen queue depth + failed count health. Feeds RPT-006. |

---

## 3. Missing Contracts / Events

### New events to publish (require owner approval per ADR-002 consumer-owned DTOs)

| Event | Version | Publisher location | Payload (consumer-owned DTO) |
|-------|---------|-------------------|------------------------------|
| `InvoiceGenerationFailed` | 1 | `InvoiceGenerationService.MarkGenerationFailedAsync` | DispatchId, SalesOrderId, BranchId, Reason, AttemptNumber, OccurredAt |
| `PaymentReceived` | 1 | `CustomerPaymentService` after successful record/allocate | PaymentId, CustomerId, BranchId, Amount, AllocatedTotal, UnallocatedAmount, OccurredAt |
| `StockMovementPosted` | 1 | `StockMovementPoster.PostInternalAsync` | MovementId, ProductId, WarehouseId, LocationId, Qty, UnitCost, MovementType, BranchId, OccurredAt |
| `StockSnapshotPosted` | 1 | `StockMovementPoster.PostInternalAsync` (post-snapshot) | LocationId, ProductId, WarehouseId, OnHandQty, AvgCost, SnapshotAt, BranchId |
| `InvoiceIssued` | existing | `InvoiceGenerationService.ProcessGenerationAsync` line 432 | Already published — Reporting consumer only |

### Contract assemblies to create

- `src/Modules/Reporting/SupplyForge.Reporting.Contracts/` — leaf contract assembly (per ADR-001/ADR-002). Contains read-model DTOs, consumer-owned event DTOs. No references to other modules' contracts.

**NOT included:** `SupplierReturnRejected`, `InspectionCompleted` v2 — INB-043 deferred per D5(b).

---

## 4. Reporting Module Structure

```
src/Modules/Reporting/
├─ SupplyForge.Reporting.Contracts/          # Leaf assembly: DTOs, consumer-owned event DTOs
│   ├─ ModuleContractsMarker.cs
│   ├─ Dto/
│   │   ├─ StockLevelDto.cs                  # RPT-020
│   │   ├─ StockMovementHistoryDto.cs        # RPT-020
│   │   ├─ InvoiceGenerationSummaryDto.cs    # RPT-006
│   │   ├─ ExecutiveDashboardDto.cs          # RPT-010 (stock value + failure count only)
│   │   ├─ ReportMetadataDto.cs              # RPT-001 last-updated
│   └─ Events/
│       ├─ InvoiceGenerationFailedV1.cs      # Consumer-owned
│       ├─ PaymentReceivedV1.cs              # Consumer-owned
│       ├─ StockMovementPostedV1.cs          # Consumer-owned
│       └─ StockSnapshotPostedV1.cs          # Consumer-owned
├─ SupplyForge.Reporting.Infrastructure/     # EF DbContext, read-model tables, migrations
│   ├─ Data/
│   │   ├─ ReportingDbContext.cs             # Owns `reporting` schema tables only
│   │   ├─ ReportingDbContextFactory.cs      # Fail-closed BranchScopeDefaults.NoScope
│   │   └─ Migrations/                       # File-only, owner approval required
│   ├─ Consumers/
│   │   ├─ InvoiceIssuedConsumer.cs          # InvoiceIssued → InvoiceGenerationSummary, ExecutiveDashboard
│   │   ├─ InvoiceGenerationFailedConsumer.cs # InvoiceGenerationFailed → InvoiceGenerationSummary
│   │   ├─ PaymentReceivedConsumer.cs        # PaymentReceived → ExecutiveDashboard
│   │   ├─ StockMovementPostedConsumer.cs    # StockMovementPosted → StockLevel, StockMovementHistory
│   │   └─ StockSnapshotPostedConsumer.cs    # StockSnapshotPosted → StockLevel bootstrap
│   ├─ Services/
│   │   ├─ StockLevelQueryService.cs         # RPT-020 query implementation
│   │   ├─ ExecutiveDashboardService.cs      # RPT-010 aggregation
│   │   ├─ InvoiceGenerationFailureService.cs # RPT-006 failure counts
│   │   ├─ CsvExportService.cs               # RPT-004 CSV export (IF D4(a))
│   │   └─ ReportMetadataService.cs          # RPT-001 last-updated tracking
│   └─ ModuleInfrastructureMarker.cs
├─ SupplyForge.Reporting.csproj              # References: Integrations.Contracts, Shared, Reporting.Contracts
└─ ModuleMarker.cs
```

### Dependency rules (MOD-1/MOD-5/MOD-6)

- Reporting references **only**: `SupplyForge.Integrations.Contracts` (for `IOutboxConsumer`, `OutboxEventEnvelope`), `SupplyForge.Shared`, `SupplyForge.Reporting.Contracts`.
- Reporting references **zero** module contract assemblies (no C/R edges). E-only subscriptions.
- Reporting DbContext owns `reporting` schema tables only. No cross-module table reads.
- Reporting has **no operational write path** — no commands, no domain mutations, no outbox publishing. It only reads `InboxMessage` for dedupe and writes its own read-model tables.

---

## 5. Read-Model Schema Proposals

All tables in `reporting` schema. Each table carries `BranchId` for branch isolation (BRN-010/012) and `LastUpdatedAt` (RPT-001).

### 5.1 `reporting.StockLevel` (RPT-020)

| Column | Type | Notes |
|--------|------|-------|
| ProductId | Guid | FK-less Guid (DM-4) |
| WarehouseId | Guid | |
| LocationId | Guid | Nullable |
| OnHandQty | decimal | |
| ReservedQty | decimal | |
| AvailableQty | decimal | Computed: OnHand − Reserved |
| StockValue | decimal | Warehouse AvgCost × OnHandQty; populated from `StockMovementPosted.UnitCost` + `StockSnapshotPosted.AvgCost` |
| LastSnapshotAt | DateTimeOffset | From `StockSnapshotPosted.SnapshotAt`; events with `OccurredAt <= SnapshotAt` are skipped during replay |
| LastUpdatedAt | DateTimeOffset | RPT-001 |
| BranchId | Guid | BRN-010 |

Primary key: (ProductId, WarehouseId, LocationId, BranchId).

### 5.2 `reporting.StockMovementHistory` (RPT-020)

| Column | Type | Notes |
|--------|------|-------|
| MovementId | Guid | |
| ProductId | Guid | |
| WarehouseId | Guid | |
| LocationId | Guid | |
| Qty | decimal | Signed per INV-010 convention |
| MovementType | string | |
| UnitCost | decimal | Nullable |
| OccurredAt | DateTimeOffset | |
| BranchId | Guid | |

Primary key: MovementId. Index on (OccurredAt, ProductId, WarehouseId, BranchId).

### 5.3 `reporting.InvoiceGenerationSummary` (RPT-006)

| Column | Type | Notes |
|--------|------|-------|
| DispatchId | Guid | |
| SalesOrderId | Guid | |
| BranchId | Guid | |
| Status | string | Succeeded / Failed / AwaitingInvoice |
| FailureCount | int | |
| LastFailureReason | string | Nullable, trimmed to 500 chars |
| LastAttemptAt | DateTimeOffset | |
| LastUpdatedAt | DateTimeOffset | RPT-001 |

Primary key: DispatchId.

### 5.4 `reporting.ExecutiveDashboard` (RPT-010, D3(b) subset)

| Column | Type | Notes |
|--------|------|-------|
| Metric | string | "StockValue", "InvoiceGenFailureCount" |
| Value | decimal | |
| AsOf | DateTimeOffset | Snapshot timestamp |
| BranchId | Guid | Nullable = company-wide |
| LastUpdatedAt | DateTimeOffset | RPT-001 |

### 5.5 `reporting.ReportMetadata` (RPT-001)

| Column | Type | Notes |
|--------|------|-------|
| ReportName | string | |
| LastUpdatedAt | DateTimeOffset | |
| BranchId | Guid | |

Primary key: (ReportName, BranchId).

---

## 6. Event Publisher / Consumer Responsibilities

### 6.1 New publisher code (in existing modules)

| Module | File | Change |
|--------|------|--------|
| Inventory | `StockMovementPoster.cs` | After successful `PostInternalAsync`, publish `StockMovementPosted` v1 in same TXN; after snapshot, publish `StockSnapshotPosted` v1 in same TXN (D1(a)) |
| Finance | `InvoiceGenerationService.cs` | In `MarkGenerationFailedAsync` failure path, publish `InvoiceGenerationFailed` v1 in same TXN (D2(a)); existing `InvoiceIssued` on success (line 432) |
| Finance | `CustomerPaymentService.cs` | After successful `AllocateAsync`/`RecordAsync`, publish `PaymentReceived` v1 in same TXN |

All publisher changes follow OUT-01: outbox row written in same DB transaction as domain change, delivered after commit by `OutboxDispatcherWorker`.

### 6.2 New consumers (in Reporting.Infrastructure.Consumers)

All consumers implement `IOutboxConsumer` (Integrations contracts), registered in `Host/ServiceCollectionExtensions.cs`. Each consumer:

1. Deserializes `OutboxEventEnvelope.PayloadJson` into a **consumer-owned DTO** (defined in `Reporting.Contracts`).
2. Checks `InboxMessage` for dedupe (OUT-02, `ClaimId` fencing) — skip if already processed.
3. Writes/updates Reporting read-model tables in a single `DbContext` transaction.
4. Marks `InboxMessage` processed; commits atomically.
5. On transient SQL error, leaves outbox message `Pending` for retry (OUT-03 at-least-once).

| Consumer | EventType | Read models updated | Idempotency key |
|----------|-----------|--------------------|-----------------|
| `InvoiceIssuedConsumer` | `InvoiceIssued` | `InvoiceGenerationSummary`, `ExecutiveDashboard` | EventId |
| `InvoiceGenerationFailedConsumer` | `InvoiceGenerationFailed` | `InvoiceGenerationSummary` (RPT-006) | EventId |
| `PaymentReceivedConsumer` | `PaymentReceived` | `ExecutiveDashboard` (AR/AP context) | EventId |
| `StockMovementPostedConsumer` | `StockMovementPosted` | `StockLevel`, `StockMovementHistory` (RPT-020) | EventId |
| `StockSnapshotPostedConsumer` | `StockSnapshotPosted` | `StockLevel` bootstrap (RPT-020) | EventId |

### 6.3 Snapshot bootstrap protocol (D1(a))

- `StockMovementPoster` publishes `StockSnapshotPosted` immediately after a successful snapshot commit.
- `StockSnapshotPostedConsumer` upserts `StockLevel` rows with `OnHandQty`, `StockValue`, `LastSnapshotAt = SnapshotAt`.
- Subsequent `StockMovementPosted` consumers skip events with `OccurredAt <= LastSnapshotAt` (already captured in snapshot) and apply events with `OccurredAt > LastSnapshotAt` as deltas.
- Recovery: on crash between snapshot commit and consumer processing, redelivery dedupes by outbox EventId via `IInbox.TryRegisterAsync` (existing pattern `Outbox.cs:61-99`).
- **Why SnapshotAt alone is insufficient:** a transaction beginning before snapshot time but committing after could be missed (snapshot read pre-commit state) or double-counted (consumer applies both snapshot and movement event). The watermark + skip rule prevents both.

---

## 7. Transaction and Idempotency Strategy

### Publisher side (existing modules)

- Outbox row enqueued via `IOutbox.EnqueueAsync` inside same `IDbSession` transaction as domain change (OUT-01, MOD-TXN-01).
- If TXN rolls back, no outbox row exists — no orphan messages.
- Event version field set to 1 (OUT-05). Breaking changes require new event version + consumer tests.

### Consumer side (Reporting)

- Dedupe via `InboxMessage` (shared-infrastructure table, MOD-1) — checked before applying projection.
- `ClaimId` fencing (OUT-02) prevents concurrent consumers from double-processing.
- Projection writes are idempotent: upsert by event-derived natural key (DispatchId, MovementId, PaymentId).
- Duplicate delivery → no-op replay (same result, no double count).
- Retry on SQL 1205 deadlock with bounded retry (pattern from `DeadlockRetry` in Shared).

### Historical projection initialization

- Reporting read models start empty. On first consumer delivery, only events from that point forward are projected.
- `StockSnapshotPosted` provides day-1 stock bootstrap (D1(a)); no separate backfill migration needed.
- **No backfill of historical data beyond snapshot** in P1B. Owner decision: if backfill needed beyond snapshot, separate one-time script (not EF migration) — excluded from this plan.

---

## 8. Branch Isolation and Permissions

- All Reporting read-model tables carry `BranchId`.
- Query services apply `IBranchGuard` + `ICurrentBranchScope` (pattern from `StockMovementHistoryService.cs:43-54`).
- Caller-supplied `BranchId` validated against accessible branches; foreign branch → empty result.
- Company-wide scope sees all branches (BRN-010).
- **P1B: No Reporting HTTP endpoints** (B-12 does not cover Reporting; service-layer queries only). Query services registered in Host DI but not exposed via endpoints.
- Permission codes not required for service-layer queries. If D4(a) later approved, permission codes (`reporting.stock.read`, `reporting.dashboard.read`) needed.
- `NFR-002` OWASP basics: all query inputs parameterized (EF Core), no raw SQL.

---

## 9. API Endpoint Proposals

**P1B: No Reporting HTTP endpoints.** Reporting is service-layer only (E-only, MOD-6).

If D4(a) is later approved, proposed routes:
- `GET /api/v1/reporting/stock-level` (filters: warehouse, period; CSV via `?format=csv`)
- `GET /api/v1/reporting/executive-dashboard`

These need permission codes and B-12-class matrix decision. **Excluded from this plan pending D4.**

---

## 10. CSV Export Design (RPT-004, IF D4(a))

- `CsvExportService` in `Reporting.Infrastructure.Services`.
- Queries Reporting read models (not operational tables) with same branch scope as query service.
- Streams CSV via `System.Formats.Csv` (no new package needed — verify availability).
- CSV filename includes report type and timestamp.
- Same `BranchId` filter as underlying query — foreign branch → empty CSV.
- PDF export explicitly P2 — not implemented.

---

## 11. Unit and Integration Test Scenarios

Test naming convention: `RPT_<id>_<scenario>` (NFR-051).

| Test name | Requirement | Type | Scenario |
|-----------|-------------|------|----------|
| `RPT_001_ReportMetadata_ShowsLastUpdated` | RPT-001 | Unit | `ReportMetadataService` returns non-null `LastUpdatedAt` |
| `RPT_002_BranchScope_ForeignBranchEmpty` | RPT-002 | Integration | Query with foreign `BranchId` returns empty result set |
| `RPT_002_BranchScope_OwnBranchVisible` | RPT-002 | Integration | Query with own `BranchId` returns matching rows |
| `RPT_003_Filter_PeriodWarehouse` | RPT-003 | Integration | Filter by period + warehouse returns correct subset (category/supplier excluded) |
| `RPT_006_InvoiceGenFailureCount` | RPT-006 | Integration | `InvoiceGenerationFailed` events increment failure count per DispatchId |
| `RPT_010_ExecDashboard_StockValue` | RPT-010 | Integration | Dashboard stock value = Σ StockLevel.StockValue per branch (warehouse-level only) |
| `RPT_010_ExecDashboard_FailureCount` | RPT-010 | Integration | Dashboard failure count = Σ InvoiceGenerationSummary.FailureCount per branch |
| `RPT_020_StockLevel_ByWarehouse` | RPT-020 | Integration | StockLevel rows grouped by warehouse match projected movements |
| `RPT_020_StockMovementHistory_Pagination` | RPT-020 | Integration | Paged movement history respects Skip/Take clamp + total count (PLT-076 pattern) |
| `RPT_020_SnapshotBootstrap_Day1` | RPT-020 | Integration | `StockSnapshotPosted` bootstraps day-1 stock; subsequent movements applied as deltas |
| `INV_081_StockValue_ByWarehouse` | INV-081 | Integration | StockLevel.StockValue matches warehouse-level WAC valuation |

### Integration test infrastructure

- `tests/Reporting.IntegrationTests/` — new project, throwaway SQL Server per run (same `ThrowawayDatabase.cs` pattern as other modules).
- Uses real EF migrations applied to throwaway DB (NFR-050).
- Tests publish events directly to the outbox (bypassing publisher modules) to isolate consumer behavior.
- `ThrowawayDatabaseCleanupTests` pattern copied from other modules.

### Architecture tests

- `tests/ArchitectureTests/` — add `ReportingModuleBoundaryTests`: Reporting references no module contract assemblies; Reporting DbContext owns only `reporting` schema; Reporting has no outbox publishing (no `IOutbox` usage for domain events).

---

## 12. Migration Plan (File-Only)

All migrations file-only, owner approval required before apply.

| Migration | Module | Summary | Risk |
|-----------|--------|---------|------|
| `B3InitialReporting` | Reporting | EnsureSchema `reporting` + CreateTables: `StockLevel`, `StockMovementHistory`, `InvoiceGenerationSummary`, `ExecutiveDashboard`, `ReportMetadata` + indexes on `BranchId`, `LastUpdatedAt` | Minimal (new schema, empty tables) |

- Applied to dev DB only after owner approval, following same backup + `dotnet ef database update` procedure as prior apply windows.
- `AllMigrationsApplyFromScratchTests` (NFR-050) must pass with the new Reporting context (11th context).
- No data seed migrations (read models start empty; `StockSnapshotPosted` provides day-1 bootstrap at runtime).

---

## 13. Increment Breakdown

### Increment 1 — Reporting module skeleton + StockMovementPosted + StockSnapshotPosted consumers (RPT-020 foundation)

- Create `src/Modules/Reporting/` project structure (Contracts, Infrastructure, csproj, ModuleMarker).
- Add `reporting` schema DbContext + `StockLevel` + `StockMovementHistory` + `ReportMetadata` tables + file-only migration `B3InitialReporting`.
- Add `StockMovementPosted` event publication in `Inventory.StockMovementPoster` (publisher change).
- Add `StockSnapshotPosted` event publication in `Inventory.StockMovementPoster` (publisher change, D1(a)).
- Add `StockMovementPostedConsumer` + `StockSnapshotPostedConsumer` in Reporting.
- Register consumers in Host `ServiceCollectionExtensions.cs`.
- Tests: `RPT_020_StockLevel_ByWarehouse`, `RPT_020_StockMovementHistory_Pagination`, `RPT_020_SnapshotBootstrap_Day1`, `INV_081_StockValue_ByWarehouse`.
- Verify: build, format, `test-all.sh` for Reporting project only.

### Increment 2 — Invoice generation failures + RPT-006

- Add `InvoiceGenerationFailed` event publication in `Finance.InvoiceGenerationService.MarkGenerationFailedAsync` (publisher change, D2(a)).
- Add `reporting.InvoiceGenerationSummary` table + migration.
- Add `InvoiceIssuedConsumer` + `InvoiceGenerationFailedConsumer` in Reporting.
- Tests: `RPT_006_InvoiceGenFailureCount`, `RPT_001_ReportMetadata_ShowsLastUpdated`.
- Verify: build, format, full `test-all.sh`.

### Increment 3 — Payment events + RPT-010 dashboard core

- Add `PaymentReceived` event publication in `Finance.CustomerPaymentService` (publisher change).
- Add `reporting.ExecutiveDashboard` table + migration.
- Add `PaymentReceivedConsumer` in Reporting.
- Tests: `RPT_010_ExecDashboard_StockValue`, `RPT_010_ExecDashboard_FailureCount`.
- Verify: build, format, full `test-all.sh`.

### Increment 4 — CSV export (RPT-004, IF D4(a)) — conditional

- Add `CsvExportService` + `RPT_004_CsvExport_SameScope` test (only if D4(a) approved).
- Tests: `RPT_004_CsvExport_SameScope`.
- Verify: build, format, full `test-all.sh`.

---

## 14. Dependencies and Owner Decisions Required

| # | Decision | Recommendation | Blocker if not decided |
|---|----------|----------------|------------------------|
| D1 | Stock snapshot strategy — `StockSnapshotPosted` v1 + Inventory publisher | Approve | RPT-020 cannot bootstrap day-1 stock |
| D2 | `InvoiceGenerationFailed` v1 publisher in `MarkGenerationFailedAsync` | Approve | RPT-006 has no failure events to consume |
| D3 | RPT-010 scope — stock value (warehouse) + failure count only | Approve | RPT-010 cannot be scoped without it |
| D4 | Reporting HTTP + permissions — defer all to post-P1B OR approve endpoints + codes | Must choose | RPT-004 is P1B; cannot satisfy without endpoints |
| D5 | INB-043 — keep deferred beyond B3 | Approve | Scope creep if included without approval |
| 6 | Approve B3 Reporting module creation (new project, new DbContext, `reporting` schema) | Approve | No B3 work can start |
| 7 | Approve new event contracts: `InvoiceGenerationFailed`, `PaymentReceived`, `StockMovementPosted`, `StockSnapshotPosted` (ADR-002) | Approve | Publisher changes cannot be made |
| 8 | Approve publisher changes in Inventory (`StockMovementPoster`), Finance (`InvoiceGenerationService`, `CustomerPaymentService`) | Approve | Reporting consumers have no events to consume |
| 9 | Approve file-only migration `B3InitialReporting` | Approve | No tables to project into |
| 10 | Approve no historical backfill (read models start empty; snapshot provides day-1 bootstrap) | Approve | Scope creep if backfill expected |
| 11 | Approve `tests/Reporting.IntegrationTests` project added to `SupplyForge.slnx` and `scripts/test-all.sh` | Approve | No test project for B3 |

### Decisions NOT needed for B3

- ADR-007 (approval engine) — not needed for Reporting
- ADR-019 / OD-05 (credit override) — not needed for Reporting
- B-12 (HTTP for Inbound/Finance) — not needed for Reporting (service-layer only)
- `SupplierReturnRejected`, `InspectionCompleted` v2 — INB-043 deferred per D5(b)

---

## 15. Explicit Exclusions (P2/P3 or deferred)

- RPT-005 saved/scheduled reports
- RPT-004 PDF export
- RPT-030–041 sales/procurement suites
- RPT-050–060 fulfillment/shipping KPIs
- RPT-010: open PO/SO value, sales period, late shipments, overdue AR, AP due, open alerts, gross margin
- RPT-020: category-level stock value, aging/slow/ABC
- AI (§5.12)
- INB-043 (`SupplierReturnRejected`, `InspectionCompleted` v2) — deferred beyond B3 per D5(b)
- Historical backfill beyond `StockSnapshotPosted` day-1 bootstrap
- Reporting HTTP endpoints (pending D4)
- Any Sales→Finance table access (MOD-9) — Reporting reads events only
- Any Inventory table access by Reporting (MOD-1) — Reporting reads `StockMovementPosted`/`StockSnapshotPosted` events only

---

## 16. Estimated Complexity

| Increment | Size | Complexity | Owner decisions |
|-----------|------|------------|-----------------|
| 1 — Skeleton + StockMovementPosted + StockSnapshotPosted | M | Medium (new module, new DbContext, snapshot protocol, first consumers) | D1, D2, D6, D7, D8, D9, D10, D11 |
| 2 — Invoice failures + RPT-006 | S | Low (one new event, two consumers) | D2, D7, D8 |
| 3 — Payments + RPT-010 | M | Medium (one new event, one consumer, dashboard aggregation) | D3, D7, D8 |
| 4 — CSV export (IF D4(a)) | S | Low–Medium (CSV service) | D4 |

Total: ~2–3 weeks of implementation effort (one developer, full test suite green between increments).

---

## 17. Files to Be Created / Modified (no changes yet — plan only)

### New files

```
docs/B3-PLAN.md                          # This plan
src/Modules/Reporting/SupplyForge.Reporting.csproj
src/Modules/Reporting/ModuleMarker.cs
src/Modules/Reporting/SupplyForge.Reporting.Contracts/ModuleContractsMarker.cs
src/Modules/Reporting/SupplyForge.Reporting.Contracts/Dto/StockLevelDto.cs
src/Modules/Reporting/SupplyForge.Reporting.Contracts/Dto/StockMovementHistoryDto.cs
src/Modules/Reporting/SupplyForge.Reporting.Contracts/Dto/InvoiceGenerationSummaryDto.cs
src/Modules/Reporting/SupplyForge.Reporting.Contracts/Dto/ExecutiveDashboardDto.cs
src/Modules/Reporting/SupplyForge.Reporting.Contracts/Dto/ReportMetadataDto.cs
src/Modules/Reporting/SupplyForge.Reporting.Contracts/Events/InvoiceGenerationFailedV1.cs
src/Modules/Reporting/SupplyForge.Reporting.Contracts/Events/PaymentReceivedV1.cs
src/Modules/Reporting/SupplyForge.Reporting.Contracts/Events/StockMovementPostedV1.cs
src/Modules/Reporting/SupplyForge.Reporting.Contracts/Events/StockSnapshotPostedV1.cs
src/Modules/Reporting/SupplyForge.Reporting.Infrastructure/Data/ReportingDbContext.cs
src/Modules/Reporting/SupplyForge.Reporting.Infrastructure/Data/ReportingDbContextFactory.cs
src/Modules/Reporting/SupplyForge.Reporting.Infrastructure/Data/Migrations/B3InitialReporting.{cs,Designer.cs}
src/Modules/Reporting/SupplyForge.Reporting.Infrastructure/Data/Migrations/ReportingDbContextModelSnapshot.cs
src/Modules/Reporting/SupplyForge.Reporting.Infrastructure/Consumers/InvoiceIssuedConsumer.cs
src/Modules/Reporting/SupplyForge.Reporting.Infrastructure/Consumers/InvoiceGenerationFailedConsumer.cs
src/Modules/Reporting/SupplyForge.Reporting.Infrastructure/Consumers/PaymentReceivedConsumer.cs
src/Modules/Reporting/SupplyForge.Reporting.Infrastructure/Consumers/StockMovementPostedConsumer.cs
src/Modules/Reporting/SupplyForge.Reporting.Infrastructure/Consumers/StockSnapshotPostedConsumer.cs
src/Modules/Reporting/SupplyForge.Reporting.Infrastructure/Services/StockLevelQueryService.cs
src/Modules/Reporting/SupplyForge.Reporting.Infrastructure/Services/ExecutiveDashboardService.cs
src/Modules/Reporting/SupplyForge.Reporting.Infrastructure/Services/InvoiceGenerationFailureService.cs
src/Modules/Reporting/SupplyForge.Reporting.Infrastructure/Services/CsvExportService.cs  # IF D4(a)
src/Modules/Reporting/SupplyForge.Reporting.Infrastructure/Services/ReportMetadataService.cs
src/Modules/Reporting/SupplyForge.Reporting.Infrastructure/ModuleInfrastructureMarker.cs
tests/Reporting.IntegrationTests/SupplyForge.Reporting.IntegrationTests.csproj
tests/Reporting.IntegrationTests/ThrowawayDatabase.cs
tests/Reporting.IntegrationTests/ThrowawayDatabaseCleanupTests.cs
tests/Reporting.IntegrationTests/RPT_001_ReportMetadataTests.cs
tests/Reporting.IntegrationTests/RPT_002_BranchScopeTests.cs
tests/Reporting.IntegrationTests/RPT_003_FilterTests.cs
tests/Reporting.IntegrationTests/RPT_004_CsvExportTests.cs  # IF D4(a)
tests/Reporting.IntegrationTests/RPT_006_InvoiceGenFailureTests.cs
tests/Reporting.IntegrationTests/RPT_010_ExecDashboardTests.cs
tests/Reporting.IntegrationTests/RPT_020_StockLevelTests.cs
tests/Reporting.IntegrationTests/RPT_020_SnapshotBootstrapTests.cs
tests/ArchitectureTests/ReportingModuleBoundaryTests.cs
```

### Modified files

```
src/Modules/Inventory/SupplyForge.Inventory.Infrastructure/StockMovementPoster.cs   # Add StockMovementPosted + StockSnapshotPosted EnqueueAsync
src/Modules/Finance/SupplyForge.Finance.Infrastructure/Services/InvoiceGenerationService.cs  # Add InvoiceGenerationFailed EnqueueAsync
src/Modules/Finance/SupplyForge.Finance.Infrastructure/Services/CustomerPaymentService.cs   # Add PaymentReceived EnqueueAsync
src/Host/SupplyForge.Host/ServiceCollectionExtensions.cs                            # Register Reporting consumers
src/Host/SupplyForge.Host/SupplyForge.Host.csproj                                   # Add project reference (if needed for explicit registration)
SupplyForge.slnx                                                                  # Add Reporting projects + test project
scripts/test-all.sh                                                               # Add Reporting.IntegrationTests step
docs/HANDOFF.md                                                                   # §2 update: B3 in progress
docs/Decision Register.md                                                         # RPT decisions if any
```

### NOT modified (per safety rules)

- No EF migrations created (plan only).
- No migrations applied.
- No existing application code changed (plan only).
- No Docker/compose changes.
- No NuGet package changes.
- No commit or push.

---

## 18. Verification Performed (this planning session)

- Phase 0: Repository verified — branch `fix/d14-inert-by-default`, HEAD `21d0aff`, remote matches, tree clean, active agent none.
- Phase 1: PRD read — `05-11-reporting-RPT.md`, `08-non-functional.md`, `11-delivery-plan.md`, `10-testing-acceptance.md`, `04a-module-map-and-rules.md`, `04b-credit-contracts-and-events.md`, `04c-idempotency-transactions-outbox.md`.
- Phase 2: Architecture inspection — all contract files, outbox publishers/consumers, `ICustomerInvoiceQuery`, `ICreditExposureQuery`, `CustomerPaymentService.AllocateAsync`, `InvoiceGenerationService`, `OutboxMessage` entity, `StockMovementPoster.PostInternalAsync`, `StockBalance`/`ProductCost` grain verification, Reporting module empty placeholder.
- Phase 3: Decision baseline — `.kilo/plans/B3-LAST-BLOCKERS.md` D1–D5 canonical scope confirmed.

### Verification NOT performed

- `dotnet build` (no code changes made in this session).
- `dotnet test` (no code changes made).
- `dotnet format --verify-no-changes` (no code changes made).
- No migrations created or applied (file-only plan).

---

**STOP: This plan awaits owner approval of decisions D1–D5 (and D6–D11) before any implementation begins.**
