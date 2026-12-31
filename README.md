# SupplyForge

Modular-monolith backend for the full goods lifecycle: **supplier → purchase → receipt → stock → sale → shipment → invoice → payment → report**. One company, three seeded branches. Portfolio backend demonstrating modular-monolith design patterns — **not a certified ERP system**.

---

## Table of Contents

- [Overview](#overview)
- [Business Workflows](#business-workflows)
- [Architecture](#architecture)
- [Module Status](#module-status)
- [Technology Stack](#technology-stack)
- [Database Architecture](#database-architecture)
- [Security & Authorization](#security--authorization)
- [Testing Strategy](#testing-strategy)
- [HTTP API Endpoints](#http-api-endpoints)
- [Prerequisites](#prerequisites)
- [Local Development Setup](#local-development-setup)
- [Configuration & Environment Variables](#configuration--environment-variables)
- [Build & Test Commands](#build--test-commands)
- [Repository Structure](#repository-structure)
- [Documentation Links](#documentation-links)
- [Known Limitations](#known-limitations)
- [License & Disclaimer](#license--disclaimer)

---

## Overview

SupplyForge is a modular-monolith ASP.NET Core Web API backend that models the end-to-end goods lifecycle within a single company and three seeded branches. Each module owns its schema and tables. Cross-module reads use public query contracts; writes use public commands or outbox events in the same ambient transaction.

The system demonstrates patterns including:
- Append-only stock ledger with immutability guards
- Weighted Average Cost (WAC) costing per product + warehouse
- Warehouse transfers with partial receiving
- Stock adjustments and opening imports
- Availability queries with branch-scoped access
- Purchase requisitions with approval workflow
- Sales orders with credit reservation and stock reservation adjustment (SAL-050)
- Fulfillment: pick, pack, dispatch, shipping, tracking
- Finance: customer invoices, payments, allocations, credit notes, three-way match
- Audit trail, idempotency, outbox, background workers

---

## Business Workflows

```
Supplier → Procurement → Receiving → Inventory → Sales → Fulfillment → Shipping → Finance → Report
```

| Stage | Module | Responsibility |
|-------|--------|----------------|
| Procurement | Procurement | Requisitions, RFQs, quotes, awards, purchase orders |
| Receiving | Inbound | Expected deliveries, goods receipt, inspection, putaway |
| Stock | Inventory | Stock movements, balances, WAC, transfers, adjustments |
| Sales | Sales | Sales orders, pricing, credit check, reservation adjustment |
| Fulfillment | Fulfillment | Pick, pack, dispatch, stock consumption |
| Shipping | Shipping | Carriers, shipments, tracking, delivery confirmation |
| Finance | Finance | Invoices, payments, allocations, credit notes, exposure |
| Reporting | Reporting | Dashboards, stock/open document reports (B3, planned) |

---

## Architecture

SupplyForge follows **Clean Architecture within each module** (Domain → Application → Infrastructure) inside a **modular monolith**. The Host owns HTTP endpoints, authentication, DI composition, and middleware. Business logic never appears in the Host, and EF Core entities are never exposed through the API.

```mermaid
flowchart LR
    subgraph Host["Host (SupplyForge.Host)"]
        H1[HTTP Endpoints]
        H2[Auth & DI Wiring]
        H3[Middleware]
    end

    subgraph PC["Platform Core (platform)"]
        PC1[Domain]
        PC2[Application]
        PC3[Infrastructure / EF Core]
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

    subgraph INT["Integrations (integrations)"]
        INT1[Outbox / integration tables]
    end

    H1 --> PC2
    H1 --> MD2
    H1 --> INV2
    PC2 --> PC1
    PC3 --> PC2
    MD2 --> MD1
    MD3 --> MD2
    INV2 --> INV1
    INV3 --> INV2
    INV2 -.->|query contracts| MD2
    MD2 -.->|outbox / events| INT1
```

### Enforced architectural rules

| Rule | Description |
|------|-------------|
| Module table ownership | No module reads or writes another module's tables |
| Cross-module reads | Use public query contracts only |
| Cross-module writes | Use public commands or outbox events in the same transaction |
| Stock movements | Only Inventory posts stock movements |
| Money/credit | Only Finance owns amounts owed/paid and credit exposure |
| Sales → Finance | Sales must never read Finance tables (SAL-074) |
| Reporting | Event-only, owns no operational writes |
| API boundary | EF entities never exposed; DTOs used for request/response |
| Dependencies | Point inward only; no circular references |

---

## Module Status

| Module | Schema | Status | HTTP Endpoints | HTTP Tests |
|--------|--------|--------|----------------|------------|
| Platform Core | `platform` | Implemented + tested | 6 (auth, api-keys) | Yes |
| Integrations | `integrations` | Implemented | 2 (outbox) | No |
| Master Data | `master_data` | Implemented + tested | **None** | N/A |
| Inventory | `inventory` | Implemented + tested | **None** | N/A |
| Procurement | `procurement` | Implemented + tested | **None** | N/A |
| Inbound | `inbound` | Implemented + tested | **None** | N/A |
| Finance | `finance` | Implemented + tested | 10 (customer invoices, payments, credit notes) | Yes |
| Sales | `sales` | Implemented + tested | **None** | N/A |
| Fulfillment | `fulfillment` | Implemented + tested | 12 (pick, pack, dispatch) | No |
| Shipping | `shipping` | Implemented + tested | 18 (carriers, shipments, tracking) | No |
| Reporting | `reporting` | Planned (B3) | 1 (purchase order comparison) | No |

**55 total registered HTTP endpoints.** 23 have HTTP-level integration tests (real Host process, HttpClient against throwaway SQL Server). 32 are implemented without HTTP tests. Five modules (Master Data, Inventory, Procurement, Inbound, Sales) have business logic implemented and tested at the service layer but expose **no HTTP endpoints** — this is a known gap for end-to-end HTTP operation.

---

## Technology Stack

| Layer | Technology | Version |
|-------|-----------|---------|
| Language | C# | .NET 10 |
| Web Framework | ASP.NET Core Web API | 10 |
| ORM | EF Core | 10 |
| Database | SQL Server | 2022 |
| Testing | xUnit | Unit + integration + architecture |
| Container | Docker Compose | SQL Server service |
| API Docs | OpenAPI | Generated from code |
| CI | GitHub Actions | Build → format → unit → architecture → integration |

**Not by default:** Microservices, Redis, RabbitMQ, MediatR, CQRS frameworks (PRD MOD-8; adding one requires an ADR).

---

## Database Architecture

- **Database:** Single SQL Server instance, one database, per-module schemas (`platform`, `master_data`, `inventory`, `procurement`, `inbound`, `finance`, `sales`, `fulfillment`, `shipping`, `reporting`, `integrations`)
- **Branch isolation:** `BranchId` denormalized on data rows; `ICurrentBranchScope` resolves per-request branch access; fail-closed by default (no accessible branch = no data visible)
- **Company:** Singleton legal entity (base currency, timezone, default language); three seeded branches (BR-01, BR-02, BR-03)
- **Migrations:** EF Core migrations per module context; applied via `dotnet ef database update` (owner approval required)

---

## Security & Authorization

| Capability | Implementation |
|------------|---------------|
| Authentication | JWT Bearer (access tokens, 15-min TTL, HS256) |
| API keys | `X-Api-Key` header via manual check on `GET /api/v1/api-keys/me` (not a registered auth scheme) |
| Authorization | Deny by default; named `perm:*` policies per endpoint |
| Branch isolation | `ICurrentBranchScope` + `IBranchGuard.RequireAccess()`; foreign branch → 404/403 (BRN-011…014) |
| Idempotency | `IIdempotencyStore.TryClaimAsync` / `CompleteAsync`; payload hash verification; ambient transaction rollback |
| Concurrency | RowVersion optimistic concurrency; `HOLDLOCK`/`UPDLOCK`/`ROWLOCK` on stock balances; SQL 1205 deadlock retry with whole-transaction replay |
| Audit | Immutable append-only audit log with before/after change maps, sensitive-field redaction, branch-scoped search |
| Secrets | No hardcoded secrets; `.env` gitignored; production fails fast on placeholder secrets (SEC-20) |
| HTTP hardening | Security headers, Cache-Control no-store on auth, 10 MB body limit, CORS default empty, conditional HSTS/HTTPS |

---

## Testing Strategy

| Test Type | Project | Database | Requirement IDs in names |
|-----------|---------|----------|-------------------------|
| Unit | 8 projects | None (pure domain logic) | Yes (NFR-051) |
| Integration | 10 projects | Throwaway SQL Server per run | Yes (NFR-051) |
| Architecture | ArchitectureTests | None | Dependency direction rules |

Integration tests run **sequentially** via `scripts/test-all.sh` to avoid SQL Server contention. Inventory, MasterData, Procurement, Inbound, Finance, Sales, Shipping, Fulfillment, and DemoData integration tests create and drop throwaway SQL Server databases per run. PlatformCore integration tests use the shared dev database.

---

## HTTP API Endpoints

### Auth (6 endpoints)
| Method | Route | Permission | PRD ID |
|--------|-------|------------|--------|
| POST | `/api/v1/auth/login` | Anonymous (rate-limited) | PLT-011/012 |
| POST | `/api/v1/auth/refresh` | Anonymous (rate-limited) | PLT-011 |
| POST | `/api/v1/users` | `create-user` | PLT-013 |
| POST | `/api/v1/auth/password-reset/request` | Anonymous (rate-limited) | PLT-013 |
| POST | `/api/v1/auth/password-reset/confirm` | Anonymous | PLT-013 |
| POST | `/api/v1/admin/users/{id:guid}/reset-password` | `perm:platform.user.manage` | PLT-013 |

### Notifications (3 endpoints)
| Method | Route | Permission | PRD ID |
|--------|-------|------------|--------|
| POST | `/api/v1/notifications` | `perm:platform.notification.raise` | PLT-050/052 |
| GET | `/api/v1/notifications` | `perm:platform.notification.read` | PLT-051 |
| POST | `/api/v1/notifications/{id}/mark-sent` | `perm:platform.notification.raise` | PLT-052/TD-2 |

### Audit (1 endpoint)
| Method | Route | Permission | PRD ID |
|--------|-------|------------|--------|
| GET | `/api/v1/audit` | `perm:platform.audit.read` | PLT-045 |

### Fulfillment (12 endpoints)
| Method | Route | Permission | PRD ID |
|--------|-------|------------|--------|
| POST | `/api/v1/fulfillment/from-sales-order` | `perm:fulfillment.pick.execute` | FUL-001 |
| GET | `/api/v1/fulfillment/{id:guid}` | `perm:fulfillment.read` | FUL-001/FUL-010 |
| GET | `/api/v1/fulfillment/by-sales-order/{salesOrderId:guid}` | `perm:fulfillment.read` | FUL-001 |
| POST | `/api/v1/fulfillment/{id:guid}/claim` | `perm:fulfillment.pick.execute` | FUL-011 |
| POST | `/api/v1/fulfillment/{id:guid}/pick-confirmations` | `perm:fulfillment.pick.execute` | FUL-012…014 |
| POST | `/api/v1/fulfillment/{id:guid}/lines/{lineId:guid}/return-picked` | `perm:fulfillment.pick.execute` | FUL-040 |
| POST | `/api/v1/fulfillment/{id:guid}/packages` | `perm:fulfillment.dispatch.execute` | FUL-020/021 |
| POST | `/api/v1/fulfillment/{id:guid}/ready-for-dispatch` | `perm:fulfillment.dispatch.execute` | FUL-002 |
| POST | `/api/v1/fulfillment/{id:guid}/dispatch` | `perm:fulfillment.dispatch.execute` | FUL-030…035 |
| GET | `/api/v1/fulfillment/dispatches/{id:guid}` | `perm:fulfillment.read` | FUL-034 |
| GET | `/api/v1/fulfillment/dispatches/{id:guid}/packing-slip` | `perm:fulfillment.read` | FUL-022 |
| POST | `/api/v1/fulfillment/{id:guid}/cancel` | `perm:fulfillment.pick.execute` | FUL-040 |

### Shipping (18 endpoints)
| Method | Route | Permission | PRD ID |
|--------|-------|------------|--------|
| POST | `/api/v1/shipping/carriers` | `perm:shipping.carrier.manage` | SHP-001 |
| PUT | `/api/v1/shipping/carriers/{id:guid}` | `perm:shipping.carrier.manage` | SHP-001 |
| GET | `/api/v1/shipping/carriers/{id:guid}` | `perm:shipping.shipment.read` | SHP-001 |
| GET | `/api/v1/shipping/shipments/{id:guid}` | `perm:shipping.shipment.read` | SHP-010 |
| GET | `/api/v1/shipping/shipments/by-sales-order/{salesOrderId:guid}` | `perm:shipping.shipment.read` | SHP-010 |
| GET | `/api/v1/shipping/shipments/{id:guid}/timeline` | `perm:shipping.shipment.read` | SHP-020 |
| POST | `/api/v1/shipping/shipments/{id:guid}/tracking-number` | `perm:shipping.shipment.manage` | SHP-011 |
| POST | `/api/v1/shipping/shipments/{id:guid}/tracking-events` | `perm:shipping.shipment.manage` | SHP-020…022 |
| POST | `/api/v1/shipping/shipments/{id:guid}/confirm-delivery` | `perm:shipping.shipment.manage` | SHP-030/031 |
| POST | `/api/v1/shipping/shipments/{id:guid}/delivery-failure` | `perm:shipping.shipment.manage` | SHP-032 |
| POST | `/api/v1/shipping/shipments/{id:guid}/cancel` | `perm:shipping.shipment.manage` | SHP-014 |
| POST | `/api/v1/shipping/shipments/{id:guid}/costs` | `perm:shipping.shipment.manage` | SHP-013 |
| POST | `/api/v1/shipping/shipments/detect-overdue` | `perm:shipping.shipment.manage` | SHP-023 |
| GET | `/api/v1/shipping/carrier-status-mappings` | `perm:shipping.shipment.read` | SHP-022 |
| POST | `/api/v1/shipping/carrier-status-mappings` | `perm:shipping.shipment.manage` | SHP-022 |

### Finance (10 endpoints)
| Method | Route | Permission | PRD ID |
|--------|-------|------------|--------|
| GET | `/api/v1/finance/customer-invoices` | `perm:finance.customerinvoice.read` | FIN-020/022 |
| GET | `/api/v1/finance/customer-invoices/{id:guid}` | `perm:finance.customerinvoice.read` | FIN-020/022 |
| POST | `/api/v1/finance/customer-payments` | `perm:finance.payment.record` | FIN-030 |
| POST | `/api/v1/finance/customer-payments/{id:guid}/allocations` | `perm:finance.payment.allocate` | FIN-030/FIN-047 |
| POST | `/api/v1/finance/customer-payments/{id:guid}/reverse` | `perm:finance.payment.record` | FIN-030 |
| POST | `/api/v1/finance/customer-credit-notes` | `perm:finance.creditnote.create` | FIN-025 |
| POST | `/api/v1/finance/customer-credit-notes/{id:guid}/apply` | `perm:finance.creditnote.apply` | FIN-025/FIN-CALC-13 |
| POST | `/api/v1/finance/customer-credit-notes/{id:guid}/void` | `perm:finance.creditnote.void` | FIN-025 |
| GET | `/api/v1/finance/customer-credit-notes` | `perm:finance.creditnote.read` | FIN-025 |
| GET | `/api/v1/finance/customer-credit-notes/{id:guid}` | `perm:finance.creditnote.read` | FIN-025 |

### API Keys (3 endpoints)
| Method | Route | Permission | PRD ID |
|--------|-------|------------|--------|
| POST | `/api/v1/api-keys` | `perm:platform.api-key.manage` | INT-050 |
| DELETE | `/api/v1/api-keys/{id:guid}` | `perm:platform.api-key.manage` | INT-050 |
| GET | `/api/v1/api-keys/me` | `X-Api-Key` header | INT-050 |

### Reporting (1 endpoint)
| Method | Route | Permission | PRD ID |
|--------|-------|------------|--------|
| GET | `/api/v1/reporting/purchase-order-comparison` | `perm:platform.audit.read` | PRC-060 |

### Health (2 endpoints)
| Method | Route | Auth | Purpose |
|--------|-------|------|---------|
| GET | `/health` | Anonymous | Liveness probe |
| GET | `/health/ready` | Anonymous | Readiness probe (DB check) |

---

## Prerequisites

- .NET 10 SDK
- Docker with Compose (for SQL Server)

---

## Local Development Setup

### 1. Clone the Repository

```bash
git clone https://github.com/AhmadZaqiq/SupplyForge.git
cd SupplyForge
```

### 2. Configure Environment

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

The host seeds the permission catalogue and system role bundles at startup (idempotent; no migration involved).

### 5. Migrations (owner approval required)

Migrations change module-owned schema and require owner approval before running:

```bash
dotnet ef database update --project <module> --startup-project src/Host/SupplyForge.Host
```

---

## Configuration & Environment Variables

| Variable | Description | Default |
|----------|-------------|---------|
| `MSSQL_SA_PASSWORD` | SQL Server sa password | (from `.env`) |
| `MSSQL_PORT` | SQL Server port | `1433` |
| `ConnectionStrings__SupplyForge` | EF Core connection string | `Server=localhost,1433;Database=SupplyForge;...` |
| `Auth__AccessTokenSecret` | JWT signing secret | (from `appsettings.json`) |
| `RateLimit__AuthIpLimit` | Auth rate limit per IP | `30` |
| `RateLimit__AuthAccountLimit` | Auth rate limit per account | `10` |
| `Security__EnforceHttps` | Enforce HTTPS/HSTS | `false` |
| `Security__MaxRequestBodyBytes` | Max request body size | `10485760` (10 MB) |
| `Email__Mode` | Email adapter: `Fake`, `Disabled`, `Smtp` | `Fake` |
| `Email__SimulateFailures` | Inject email failures for tests | `false` |

See `src/Host/SupplyForge.Host/appsettings.json` for the full configuration structure.

---

## Build & Test Commands

```bash
# Build the complete solution
dotnet build

# Verify formatting (part of CI gate)
dotnet format SupplyForge.slnx --verify-no-changes

# Run all tests sequentially (recommended to avoid SQL Server contention)
./scripts/test-all.sh

# Run individual test projects
dotnet test tests/Inventory.UnitTests/
dotnet test tests/Inventory.IntegrationTests/
dotnet test tests/ArchitectureTests/
```

Integration tests for Inventory create and drop throwaway SQL Server databases per test run. PlatformCore integration tests connect to the shared dev database.

---

## Repository Structure

```
SupplyForge/
├── src/
│   ├── Host/SupplyForge.Host/          # HTTP endpoints, auth, DI, middleware
│   ├── Modules/
│   │   ├── PlatformCore/               # users, roles, permissions, audit, notifications
│   │   ├── Integrations/               # outbox / integration tables
│   │   ├── MasterData/                 # company, branches, products, partners, warehouses
│   │   ├── Inventory/                  # stock movements, balances, WAC, transfers
│   │   ├── Procurement/                # requisitions, POs, RFQs, quotes
│   │   ├── Inbound/                    # expected deliveries, goods receipt, putaway
│   │   ├── Finance/                    # invoices, payments, credit notes, three-way match
│   │   ├── Sales/                      # sales orders, credit reservation, SAL-050
│   │   ├── Shipping/                   # carriers, shipments, tracking
│   │   └── Fulfillment/                # pick, pack, dispatch
│   │   └── Reporting/                  # dashboards, reports (B3, planned)
│   └── Shared/                         # cross-cutting contracts
├── tests/
│   ├── ArchitectureTests/              # dependency direction, module boundaries
│   ├── PlatformCore.UnitTests/
│   ├── PlatformCore.IntegrationTests/
│   ├── MasterData.UnitTests/
│   ├── MasterData.IntegrationTests/
│   ├── Inventory.UnitTests/
│   ├── Inventory.IntegrationTests/
│   ├── Inbound.UnitTests/
│   ├── Inbound.IntegrationTests/
│   ├── Procurement.UnitTests/
│   ├── Procurement.IntegrationTests/
│   ├── Finance.UnitTests/
│   ├── Finance.IntegrationTests/
│   ├── Sales.UnitTests/
│   ├── Sales.IntegrationTests/
│   ├── Shipping.UnitTests/
│   ├── Shipping.IntegrationTests/
│   ├── Fulfillment.IntegrationTests/
│   ├── Reporting.UnitTests/
│   ├── Reporting.IntegrationTests/
│   └── DemoData.IntegrationTests/
├── tools/                              # DemoDataGenerator (seed data tool)
├── scripts/                            # quota, checkpoint, test-all, perf
├── docs/
│   ├── prd/                            # product requirements (34 section files)
│   ├── HANDOFF.md                      # session continuity
│   ├── TRACEABILITY.md                 # requirement → status mapping
│   ├── Decision Register.md            # accepted owner decisions
│   ├── DATABASE-GUIDE.md               # verified database structure
│   ├── A0-PROGRESS.md … A4-PROGRESS.md # increment logs
│   ├── B1-PROGRESS.md … B4-PROGRESS.md # increment logs
│   ├── audit-remediation/              # audit remediation plan & register
│   ├── perf-results.md                 # performance measurements
│   └── _archive/                       # archived PRD (single-file)
├── ADR/                                # architecture decisions (001–016)
├── .github/workflows/ci.yml            # GitHub Actions CI
├── docker-compose.yml                  # SQL Server service
├── Dockerfile                          # Host container image
├── SupplyForge.slnx                    # solution file
├── README.md                           # this file
├── AGENTS.md                           # AI-assisted development rules
├── opencode.json                       # OpenCode configuration
└── .env.example                        # environment variable template
```

---

## Documentation Links

| Document | Location | Purpose |
|----------|----------|---------|
| Product Requirements | `docs/prd/INDEX.md` | PRD navigation (start here) |
| Architecture Decisions | `ADR/ADR-001.md … ADR-016.md` | Accepted ADRs |
| Owner Decisions | `docs/Decision Register.md` | ADR acceptance, OD-n items, Q-n questions |
| Session Handoff | `docs/HANDOFF.md` | Current operational state |
| Traceability Matrix | `docs/TRACEABILITY.md` | Requirement ID → status mapping |
| Database Guide | `docs/DATABASE-GUIDE.md` | Verified database structure |
| Increment Logs | `docs/A0-PROGRESS.md … B4-PROGRESS.md` | Per-slice progress |
| AI Agent Rules | `AGENTS.md` | Project rules for AI-assisted development |
| Engineering Library | `my-ai-knowledge/AGENTS.md` | Reusable engineering knowledge |

---

## Known Limitations

1. **No HTTP endpoints for core business modules.** Master Data, Inventory, Procurement, Inbound, and Sales have business logic implemented and tested at the service layer but expose **zero HTTP endpoints**. End-to-end workflow operation via HTTP is not possible for these modules.

2. **Sales order line edit (SAL-050)** is implemented at the service layer (`ReservationService.AdjustLineReservationAsync` + `SalesOrderService.EditConfirmedLineAsync`) with 16 integration tests, but has no HTTP endpoint to trigger it.

3. **API key auth is not a registered authentication scheme.** It is a manual `X-Api-Key` header check inside `GET /api/v1/api-keys/me` (`.AllowAnonymous()`). JWT Bearer is the only registered scheme.

4. **Outbox dispatcher** — rows are written to the outbox but a background dispatcher to deliver them is planned, not fully owned (PLT-071 partially resolved).

5. **P2/P3 features not implemented:** AI (§5.12), real payment/carrier sandboxes, customer returns workflow, lots, stock counts, PDF invoices, supplier agreements.

6. **This is a portfolio backend, not a certified ERP.** Not intended for production use without thorough security review, testing, and compliance validation.

---

## License & Disclaimer

No license file exists in this repository. SupplyForge is a portfolio backend demonstrating modular-monolith design patterns. It is not a certified ERP system and is not intended for production use without thorough security review, testing, and compliance validation.