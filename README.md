# SupplyForge

Modular-monolith backend for the full goods lifecycle: supplier → purchase → receipt → stock → sale → shipment → invoice → payment → report. One company, three seeded branches. Portfolio backend, not a certified ERP.

## Table of Contents

- [Overview](#overview)
- [Architecture](#architecture)
- [Technology Stack](#technology-stack)
- [Implemented Functionality (through A1-11)](#implemented-functionality-through-a1-11)
- [Project Structure](#project-structure)
- [Getting Started](#getting-started)
- [Verification Results (A1-10, 2026-11-27)](#verification-results-a1-10-2026-11-27)
- [Migration Status](#migration-status)
- [CI/CD Status](#cicd-status)
- [Testing Strategy](#testing-strategy)
- [Security Considerations](#security-considerations)
- [Contribution Guidelines](#contribution-guidelines)
- [License](#license)
- [Disclaimer](#disclaimer)

## Overview

SupplyForge is a modular-monolith ASP.NET Core Web API backend covering the end-to-end goods lifecycle within a single company and three seeded branches. Each module owns its schema and tables; cross-module reads use public query contracts and writes use public commands or outbox events in the same transaction. The system is implemented as a portfolio demonstration of modular-monolith design patterns, including an append-only stock ledger, weighted average cost (WAC), warehouse transfers with partial receiving, adjustments, opening imports, replenishment alerts, availability queries, and branch-isolated access control.

## Architecture

SupplyForge follows Clean Architecture within each module: Domain → Application ← Infrastructure. The Host owns HTTP endpoints, authentication wiring, DI composition, and middleware. Business logic never appears in the Host, and EF entities are never exposed through the API.

```mermaid
flowchart LR
    subgraph Host["Host (SupplyForge.Host)"]
        H1[Endpoints / Controllers]
        H2[Auth & DI wiring]
        H3[Middleware]
    end

    subgraph MD["Master Data (master_data)"]
        MD1[Domain]
        MD2[Application]
        MD3[Infrastructure / EF Core]
    end

    subgraph INV["Inventory (inventory)"]
        INV1[Domain]
        INV2[Application]
        INV3[Infrastructure / EF Core]
    end

    subgraph PC["Platform Core (platform)"]
        PC1[Domain]
        PC2[Application]
        PC3[Infrastructure / EF Core]
    end

    subgraph INT["Integrations (integrations)"]
        INT1[Outbox / integration tables]
    end

    subgraph Shared["Shared (cross-cutting)"]
        S1[Auditing, idempotency, sequencing contracts]
    end

    H1 --> MD2
    H1 --> INV2
    H1 --> PC2
    MD2 --> MD1
    MD3 --> MD2
    INV2 --> INV1
    INV3 --> INV2
    PC2 --> PC1
    PC3 --> PC2
    INV2 -.->|query contracts| MD2
    MD2 -.->|outbox / events| INT1
    MD3 -.->|no cross-module EF FK| INT1

    classDef default fill:#f9f9f9,stroke:#333,stroke-width:1px;
    classDef host fill:#e1f5e1,stroke:#2e7d32,stroke-width:2px;
    class H1,H2,H3 host;
```

### Module ownership

| Module | Schema | Owns |
|--------|--------|------|
| Platform Core | `platform` | users, roles, permissions, branch/warehouse scope, audit, notifications, API keys, auth |
| Integrations | `integrations` | outbox / integration-adjacent tables |
| Master Data | `master_data` | company, branches, product catalogue, partners, tax rates, payment terms, reason codes, warehouses, storage locations |
| Inventory | `inventory` | stock movements, stock balances, product cost (WAC), transfers, adjustments, opening imports |
| Shared kernel | cross-cutting | auditing interfaces, idempotency, sequencing, notifications contracts |

### Enforced architectural rules

- No module reads or writes another module's tables. Cross-module reads go through public query contracts; writes go through public commands or events published to the outbox in the same transaction.
- Only Inventory posts stock movements. Sales must never read Finance tables.
- Reporting is event-only and owns no operational writes.
- EF entities are never exposed through the API; request/response DTOs are used.
- Dependencies point inward only; no circular references.
- Inventory references MasterData.Contracts only — no cross-module implementation dependency.

## Technology Stack

| Layer | Technology | Version |
|-------|-----------|---------|
| Language | C# | .NET 10 |
| Web Framework | ASP.NET Core Web API | — |
| ORM | EF Core | 10 |
| Database | SQL Server | 2022 |
| Testing | xUnit | unit + integration + architecture |
| Container | Docker Compose | SQL Server service |
| API Docs | OpenAPI | generated from code |
| CI | GitHub Actions | build → format verify → unit tests → architecture tests → integration tests (all 18 test projects) |

## Implemented Functionality (through A1-11)

### Master Data and Organizational Structure

- **Company** — singleton legal entity with profile fields (base currency, timezone, default language)
- **Branches** — three seeded branches with unique codes
- **Product catalogue** — products with code, name, description, status lifecycle (Active/Inactive/Archived), category hierarchy, unit of measure with conversions
- **Partners** — suppliers and customers with statuses, credit limits, addresses (default shipping/billing)
- **Shared lookups** — tax rates, payment terms, reason codes
- **Warehouses** — branch-owned, unique company-wide code
- **Storage Locations** — five location types (Receiving, Quarantine, Storage, Returns, Staging), warehouse-owned; Blocked is a separate per-location flag

### Branch and Warehouse Scope

- `ICurrentBranchScope` resolves per-request branch access (branch IDs + company-wide flag + `CanAccess(Guid)`)
- Fail-closed by default: a request with no accessible branch sees nothing
- System scope (for seed/migration/background jobs) is set only by the Host, never from HTTP
- Branch validation is enforced at the Inventory layer via `IWarehouseBranchResolver` (Inventory references MasterData.Contracts only — no cross-module implementation dependency)

### Inventory: Stock Movements and Posting

- **StockMovement** — immutable append-only ledger (INSERT-only after creation; INV-010/012)
- **Qty sign convention** — Issue/TransferOut/AdjustmentOut = negative; Receipt/TransferIn/AdjustmentIn/OpeningBalance = positive
- **StockBalance** — unique on (ProductId, WarehouseId, LocationId); concurrency protected with HOLDLOCK/UPDLOCK
- **ProductCost** — WAC cost bucket per (ProductId, WarehouseId), scale-8 rounding
- **StockMovementPoster** — atomic posting inside the ambient session: HOLDLOCK on StockBalance + ProductCost, WAC application, idempotency claim/complete, no `FailAsync` (rollback via ambient transaction)
- **Negative stock protection** — poster rejects issues/transfers/adjustments that would drive on-hand below zero (INV-NEG)
- **StockMovement** fields — `BranchId` (denormalized from warehouse at posting), `CreatedByUserId` (nullable, for system scope), `CorrelationId` (traces to HTTP request correlation ID)
- **DB-level immutability** — INSTEAD OF UPDATE/DELETE triggers on `inventory.StockMovement` + DENY UPDATE/DELETE at database level

### Warehouse Transfers and Partial Receiving

- **Transfer document lifecycle** — Draft → Approved → (same-warehouse: Closed atomically) / (inter-warehouse: In Transit → Received → Closed)
- **Same-warehouse location move** — TransferOut + TransferIn posted atomically in one ambient transaction → Closed
- **Inter-warehouse** — Shipping (TransferOut → In Transit) and Receiving (TransferIn → ReceivedQty increment) are separate ambient transactions per leg/receipt
- **Source WAC preservation** — TransferOut mutates `movement.UnitCost` in place; each partial TransferIn reads the original TransferOut's UnitCost — every partial receipt uses the same source WAC
- **Concurrent receive serialization** — `WITH (UPDLOCK, ROWLOCK, HOLDLOCK)` on the Transfer row serializes concurrent receives; ShippedQty/ReceivedQty re-read inside the lock
- **Over-receipt prevention** — ReceiveQty cannot exceed remaining shipped quantity
- **Transfer shortfall reconciliation (INV-032)** — transfer-shortfall Adjustment with `SourceDocumentType="Transfer"`, `SourceDocumentId=TransferId` — audit/documentation only, creates no StockMovements, Status=Posted; duplicate prevention via idempotency claim

### Adjustments (INV-040)

- **Adjustment lifecycle** — Draft → Approved → Posted → Rejected
- **Normal adjustment** — posts AdjustmentIn/AdjustmentOut movements via the poster; negative-stock guard enforced
- **Transfer-shortfall adjustment** — audit-only, Status=Posted, no movements
- **Reject** permitted from Draft, Approved; not from Posted or Rejected
- **INV-041** (threshold approval, creator cannot approve) — implemented as Option B per ADR-007: direct per-document gating in `TransferOrchestrator`/`AdjustmentOrchestrator` (Transfer=5000m, Adjustment=1000m, inter-branch always requires approval, PLT-032 no-self-approve, `perm:approval.approve`); ADR-007 Proposed, owner acceptance pending

### Opening Imports (INV-014)

- **OpeningImport lifecycle** — Draft → Validated (dry-run, no movements) → Posted → Rejected
- **Dry-run validation** — validates qty > 0, LocationId present, warehouse exists and is branch-accessible; no StockMovements posted
- **Posting** — creates OpeningBalance movements via the poster; idempotency key per line (`opening:{ImportId}:line:{Index}`)
- **LocationId required** because the poster locks StockBalance by (ProductId, WarehouseId, LocationId)

### Weighted Average Cost (WAC)

- Bucket = ProductId + WarehouseId
- Opening blend, receipt blend, issue blend, transfer blend
- Scale-8 rounding, no negative average
- WAC-01…06, WAC-08…11 implemented; WAC-07 (reversal eligibility) blocked on OD-03

### Transaction Handling

- **AmbientDbSession** — one shared `SqlConnection` + `DbTransaction`, enlists every joined DbContext via `SetDbConnection` + `UseTransactionAsync`
- All joined contexts share the same connection string (one SQL Server, per-module schemas)
- Commit once; rollback on failure
- `InventoryDbContext.SaveChangesAsync` rejects Modified/Deleted on `StockMovement` (INSERT-only)

### Idempotency

- `IIdempotencyStore.TryClaimAsync` returns Claimed/AlreadyCompleted/PayloadMismatch/InProgress
- `CompleteAsync` marks completed; failed claims roll back with ambient transaction (no `FailAsync`)
- Idempotency keys include document type, document ID, and line index where applicable

### Concurrency Protection

- `StockBalance` locked with `HOLDLOCK` on (ProductId, WarehouseId, LocationId)
- `ProductCost` locked with `HOLDLOCK/UPDLOCK`
- Transfer row locked with `WITH (UPDLOCK, ROWLOCK, HOLDLOCK)` during receive
- Concurrent balance inserts serialized; retry allows all to succeed

### Replenishment (INV-060, INV-061)

- **ReorderPoint** per ProductId + WarehouseId (WarehouseId nullable = company-wide)
- `ReplenishmentService.CheckReorderPointsAsync` — when Available + Incoming < ReorderPointQty, marks `ReorderPoint.IsAlerted = true` and posts `StockBelowReorderpoint` to the outbox
- `ClearRecoveredAlertsAsync` — resets `IsAlerted = false` when stock recovers above threshold (alert once per breach until recovered)
- Runs inside ambient session with HOLDLOCK on ReorderPoint row to prevent double-alerting under concurrent execution
- System-only operation (no HTTP endpoint)

### Stock Reconciliation (INV-011)

- `StockReconciliationService` — read-only comparison of `StockBalance.OnHand` vs `SUM(StockMovement.Qty)` per (ProductId, WarehouseId, LocationId); reports discrepancies; never modifies inventory
- 7 integration tests on throwaway databases

### Movement History (INV-013)

- `StockMovementHistoryService` — paginated movement history with filters (product, warehouse, location, movement type, date range)
- 13 integration tests on throwaway databases

### Availability Query (INV-100)

- `AvailabilityQueryService` returns all stock buckets per product+warehouse: OnHand, Available (eligible on-hand minus reserved), Reserved, Blocked, InTransit, IncomingQty, IncomingDate
- Branch scope enforced: caller must have access to warehouse's branch

### Returns Location Guard (INV-091)

- `StockMovementPoster` rejects inbound (Qty > 0) movements to LocationType = "Returns" locations
- Outbound movements to Returns locations are allowed

### Background Workers and Outbox

- `ReplenishmentWorker` — BackgroundService polling `ReplenishmentService.CheckReorderPointsAsync` + `ClearRecoveredAlertsAsync` on configurable interval
- `OutboxDispatcher` / `OutboxDispatcherWorker` — outbox delivery loop with dead-letter read and manual retry API
- `NotificationRetryWorker` — notification delivery retry with dead-letter

### Branch Isolation (BRN-011…014)

- `BranchGuard` (`IWarehouseBranchResolver` + `ICurrentBranchScope`) enforces branch access on all inventory operations
- Transfer creation, approval, shipping, receiving, closing, cancellation — all validate branch access
- Adjustment creation, approval, posting, rejection — all validate branch access
- Opening import creation, validation, posting, rejection — all validate branch access

## Project Structure

```
SupplyForge/
├── src/
│   ├── Host/SupplyForge.Host/          # HTTP endpoints, auth wiring, DI composition, middleware
│   ├── Modules/
│   │   ├── PlatformCore/               # users, roles, permissions, scope, audit, notifications
│   │   ├── Integrations/               # outbox / integration tables
│   │   ├── MasterData/                 # company, branches, products, partners, warehouses, locations
│   │   └── Inventory/                  # stock movements, balances, WAC, transfers, adjustments, opening imports
│   │   └── Procurement/                # purchase requisitions (PRC-001/PRC-002, A2-1b committed on main)
│   └── Shared/                         # cross-cutting contracts (auditing, idempotency, sequencing)
├── tests/
│   ├── ArchitectureTests/              # dependency direction, module boundary rules
│   ├── PlatformCore.UnitTests/
│   ├── PlatformCore.IntegrationTests/
│   ├── MasterData.UnitTests/
│   ├── MasterData.IntegrationTests/
│   ├── Inventory.UnitTests/
│   └── Inventory.IntegrationTests/     # throwaway SQL Server databases per test run
├── docs/
│   ├── prd/                            # product requirements (INDEX.md → navigation)
│   ├── A0-PROGRESS.md                  # increment log (slice A0)
│   ├── A1-PROGRESS.md                  # increment log (slice A1)
│   ├── HANDOFF.md                      # session continuity
│   ├── Decision Register.md            # accepted owner decisions
│   └── DATABASE-GUIDE.md               # verified database structure
├── ADR/                                # accepted architecture decisions (001–006, 008, 009)
├── .kilo/plans/                        # execution plans (not authoritative)
├── scripts/                            # quota and checkpoint tooling
├── README.md                           # this file
├── AGENTS.md                           # AI-assisted development agreements
├── HANDOFF.md                          # root handoff (redirect to docs/HANDOFF.md; not byte-identical)
└── docker-compose.yml                  # SQL Server service
```

## Getting Started

### Prerequisites

- .NET 10 SDK
- Docker with Compose (for SQL Server)

### 1. Clone the Repository

```bash
git clone https://github.com/AhmadZaqiq/SupplyForge.git
cd SupplyForge
```

### 2. Configuration

```bash
cp .env.example .env   # first time; adjust MSSQL_SA_PASSWORD if needed
```

The `.env` file is gitignored and contains only local development secrets. Never commit it.

### 3. Start SQL Server

```bash
docker compose up -d sqlserver
```

### 4. Run the Host

```bash
dotnet run --project src/Host/SupplyForge.Host
```

The host seeds the permission catalogue and system role bundles at startup (idempotent; no migration involved). The Master Data seed skips with a warning when `master_data` schema is absent, so a pre-A1 database still boots.

### 5. Migrations (owner approval required)

Migrations change module-owned schema and require owner approval before running. All 49 migrations across 10 contexts were applied to the dev database on 2026-12-16 (per-context history in `docs/MIGRATION-APPLY-READINESS.md`). A later read-only check found the dev DB at **51 migrations** — 2 more than this branch's 49 — the extra 2 being the B3 migrations (`20261217015630_B3InventoryVersionColumn`, `20261217015803_B3InitialReporting`) applied by an unidentified actor after the 2026-12-16 authorization. Pending relative to this branch: 0; unexplained dev-DB drift: 2 (B3). When applying to other environments:

```bash
dotnet ef database update --project <module> --startup-project src/Host/SupplyForge.Host
```

### 6. Tests and Format

```bash
dotnet build                          # 0 errors; 16 pre-existing NU1903 warnings (Microsoft.Bcl.Cryptography 10.0.2)
dotnet test                           # unit + integration + architecture tests
dotnet format --verify-no-changes     # formatting check
```

Integration tests for Inventory create and drop throwaway SQL Server databases per test run. PlatformCore integration tests connect to the shared dev database (requires the `IsCompanyWide` migration to be applied).

## Verification Results (full gate, pre-B4 baseline 2026-12-16; B4 gate in progress)

All 18 test projects run **sequentially** via a single `scripts/test-all.sh` invocation on real SQL Server throwaway DBs. Pre-B4 baseline **1374/1374 passed**, EXIT=0, zero Failed. B4 adds `B4_HardeningHttpTests` (7), `B4_ApiKeyAuthTests` (8) and `B4_RefreshTokenConcurrencyTests` (1) — 16 B4 acceptance tests, all green locally; full gate re-run target **1374+/1374+, EXIT=0**.

| Check | Result |
|-------|--------|
| `dotnet build` | 0 errors; NU1903 cleared by `Microsoft.Bcl.Cryptography` 11.0.1 pin (NU1510 pre-existing) |
| Unit tests (8 projects) | 542/542 passed (Inventory 49, PlatformCore 83, MasterData 24, Procurement 57, Inbound 75, Finance 231, Sales 12, Shipping 11) |
| ArchitectureTests | 22/22 passed |
| Integration tests (10 projects) | 825/825 passed (Architecture 22, Inventory 194, PlatformCore 300, MasterData 58, Procurement 20, Inbound 37, Finance 113, Sales 34, Shipping 25, Fulfillment 22) |
| B4 acceptance tests | 16/16 passed (hardening/readiness 7, ApiKey 8, refresh-token concurrency 1) |
| Full gate (`scripts/test-all.sh`, single invocation) | 1374/1374, 18 projects, EXIT=0 (pre-B4 baseline); B4 re-run in progress |
| `dotnet format --verify-no-changes` | Clean |
| Migrations from scratch (NFR-050) | All 10 contexts apply on an empty DB |
| Migrations applied to dev DB | 49 applied 2026-12-16; dev DB now at 51 (2 unexplained B3 migrations) |

## Migration Status

All 49 migrations across 10 contexts are applied to the dev database (2026-12-16); a later read-only check found 51 total (2 unexplained B3 migrations). Per-context history and table counts are in `docs/MIGRATION-APPLY-READINESS.md` §1b.

## CI/CD Status

- `.github/workflows/ci.yml` runs all test projects one step at a time (never in parallel) against real SQL Server: unit (Inventory, PlatformCore, MasterData, Procurement, Inbound, Finance, Sales, Shipping), Architecture, and integration (Inventory, PlatformCore, MasterData, Procurement, Inbound, Finance, Sales, Shipping, Fulfillment) — 18 test projects total via `scripts/test-all.sh`.

## Testing Strategy

| Test Type | Project | Database | Requirement IDs in names |
|-----------|---------|----------|-------------------------|
| Unit | `tests/Inventory.UnitTests/` | None (pure domain logic) | Yes (NFR-051) |
| Integration | `tests/Inventory.IntegrationTests/` | Throwaway SQL Server per run | Yes (NFR-051) |
| Architecture | `tests/ArchitectureTests/` | None | Dependency direction rules |

For sequential test execution (avoids SQL Server contention from concurrent integration projects), use `scripts/test-all.sh` (see `scripts/README.md` §4).

Requirement IDs are included in test names (NFR-051). Unit tests cover pure domain logic with no database. Integration tests use throwaway SQL Server databases per run for Inventory, or the shared dev database for PlatformCore. Architecture tests enforce dependency direction and module boundary rules.

## Security Considerations

- JWT Bearer authentication (access tokens, 15-min TTL, HS256).
- API keys via `X-Api-Key` header as a registered `ApiKey` authentication scheme (ADR-006/ADR-009, `X-Api-Key` frozen) on `GET /api/v1/api-keys/me` (`RequireAuthorization("ApiKey")`); JWT does not satisfy the ApiKey scheme and an API key does not authenticate JWT-only endpoints. `missing_api_key` / `invalid_api_key` ProblemDetails bodies preserved via `ApiKeyAuthFailureMiddleware`.
- Authorization is deny by default: every request re-authorizes.
- Endpoints declare named `perm:*` policies.
- Unauthenticated/under-permitted callers get 401/403.
- SEC-20: Production startup fails fast on placeholder secrets.
- Rate limiting on auth endpoints (per IP and per account).
- Host container runs as the non-root `app` user (`USER app` before `ENTRYPOINT`; B4-1); verified `uid=1654(app)`, `/health` 200. The app connects to SQL Server as a least-privilege `supplyforge_app` login (`db_datareader`+`db_datawriter`+`EXECUTE` only, no DDL) provisioned via `scripts/db/create-app-login.sql`.
- Conditional HSTS/HTTPS enforced only when `Security:EnforceHttps=true` (B4-2); security headers on all responses (X-Content-Type-Options nosniff, X-Frame-Options DENY, Referrer-Policy no-referrer, CSP default-src 'none'); Cache-Control: no-store on `/api/v1/auth/*`; 10 MB request-body limit (413); CORS default empty.
- `GET /health/ready` (anonymous, `AddDbContextCheck<PlatformCoreDbContext>`) returns 200 healthy with DB / 503 when the DB is unreachable, without leaking the connection string (B4-3).
- No secrets, tokens, or passwords are hardcoded or logged.
- `.env` is gitignored; real secrets arrive via environment variables.

## Contribution Guidelines

1. Read `docs/HANDOFF.md` and `AGENTS.md` before starting work
2. Follow the reading protocol: PRD INDEX → Core set → slice files → one requirement at a time
3. Put requirement IDs in test names (NFR-051) and commit/PR titles
4. Run `dotnet build`, `dotnet test`, and `dotnet format --verify-no-changes` after changes
5. Never commit, push, or deploy without explicit owner approval
6. Do not invent APIs, files, requirements, or results — ask when uncertain
7. Preserve existing uncommitted work; check `git status` before editing

## License

No license file exists in this repository. This is a portfolio project, not a certified ERP system.

## Known Limitations

- **INV-041 / ADR-007:** ADR-007 exists as Proposed (not accepted by owner). INV-041 implemented as Option B on branch `fix/plt-032-failclosed`; owner acceptance pending. PRC-003/004 gated on ADR-007 acceptance. Do NOT proceed to PRC-003/004 or A2-2 without ADR-007 acceptance.
- MD-003 (Employee directory) placement undecided
- Q-C (`IsCompanyWide` migration) dev DB application status unverified
- **Inventory.IntegrationTests (INV_032, StockMovementHistoryTests):** status is **UNKNOWN** until CI runs against real SQL Server. `INV_032_TransferShortfall_Adjustment_AuditOnly_NoMovements` failed locally with "Only Approved transfers can be shipped"; `StockMovementHistoryTests.INV_013_History_*` failures could not be verified locally. Do not claim pre-existing or regression until CI results are available. SQL Server was unavailable locally (Docker daemon not running, port 1433 not listening).
- No migrations applied to the shared development database

## Disclaimer

SupplyForge is a portfolio backend demonstrating modular-monolith design patterns. It is not a certified ERP system and is not intended for production use without thorough security review, testing, and compliance validation.
