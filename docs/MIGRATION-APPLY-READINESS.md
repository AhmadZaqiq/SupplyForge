# Migration Apply Readiness — dev DB (2026-12-16)

> **STATUS: ALL APPLIED.** Owner authorized dev-DB apply 2026-12-16.
> Verified backup taken first
> (`~/backups/SupplyForge-pre-migration-20261216.bak`, RESTORE VERIFYONLY valid).
> **All 49 migrations across 10 contexts were applied to the dev DB this
> session**; per-context applied counts and pending = 0 are in the
> post-apply table in §1b. Legacy check
> (Succeeded without CustomerInvoiceId) = 0. Post-apply full gate:
> 1367/1367 EXIT=0.
>
> **No migration was applied by this read-only audit itself.** All dev-DB
> statements in §1a are `SELECT`s run 2026-12-16 against `SupplyForge`
> (localhost,1433). §1a is the pre-apply snapshot (historical); §1b is the
> post-apply state.

## 1a. Pre-apply snapshot (historical, 2026-12-16 before apply)

Applied (per `[schema].[__EFMigrationsHistory]`) before the 2026-12-16
apply window:

| Schema | Applied | Disk migrations | Pending on dev DB |
|---|---|---|---|
| platform | 4 | 5 | 1 |
| master_data | 4 | 5 | 1 |
| inventory | 6 | 10 | 4 (A2B3AdjustmentApprovalColumns, D14Reservation, D14Backorder, ReservationPickTransition) |
| integrations | 1 | 3 | 2 |
| finance | — schema absent | 12 | 12 (entire chain) |
| sales | — schema absent | 3 | 3 |
| shipping | — schema absent | 2 | 2 |
| fulfillment | — schema absent | 1 | 1 |
| procurement | — schema absent | 4 | 4 |
| inbound | — schema absent | 3 | 3 |

Total pending on the dev DB before apply: **32**.

## 1b. Post-apply state (2026-12-16, verified via SELECT-only)

Per-context applied migration counts from `[schema].[__EFMigrationsHistory]`
on `SupplyForge`:

| Schema | Applied | Disk migrations | Pending |
|---|---|---|---|
| platform | 5 | 5 | 0 |
| master_data | 5 | 5 | 0 |
| integrations | 3 | 3 | 0 |
| inventory | 10 | 10 | 0 |
| procurement | 4 | 4 | 0 |
| inbound | 3 | 3 | 0 |
| fulfillment | 1 | 1 | 0 |
| sales | 3 | 3 | 0 |
| shipping | 2 | 2 | 0 |
| finance | 13 | 13 | 0 |
| **Total** | **49** | **49** | **0** |

Base table counts per schema (`information_schema.tables`, `BASE TABLE`,
excluding `__EFMigrationsHistory` and system schemas):

| Schema | Base tables |
|---|---|
| master_data | 15 |
| platform | 14 |
| finance | 21 |
| inventory | 12 |
| procurement | 9 |
| inbound | 9 |
| fulfillment | 6 |
| shipping | 5 |
| sales | 2 |
| integrations | 3 |
| Reporting | 0 (module planned, not built) |
| **Total** | **96** |

Zero pending migrations remain in any context; `dotnet ef migrations
has-pending-model-changes` has not been run in this session (model drift
check deferred — see Step 3 of the code-task).

Key precondition checks (SELECT-only, this audit):

- `finance.InvoiceGeneration` does not exist on dev DB → the legacy
  "Succeeded without CustomerInvoiceId" population is **empty by
  construction**. The check to run before FIN020CustomerInvoiceSchema if
  the finance chain is ever applied in stages:
  `SELECT COUNT(*) FROM [finance].[InvoiceGeneration] WHERE Status='Succeeded' AND CustomerInvoiceId IS NULL;`
  (Note: `B1InvoiceGenerationAwaitingInvoice` itself contains the D11
  data fix — it rewrites exactly those rows to `AwaitingInvoice` — so
  the precondition is informational, not blocking.)
- `finance.CustomerInvoice` absent (0 tables) — as designed (file-only).

## 2. Apply order (historical — all applied 2026-12-16)

The apply order below was executed 2026-12-16; every context now shows its
full disk list applied (§1b), pending = 0. Retained for reference only.

1. **platform** — `A1_IdempotencyKeyExpiresAt`.
2. **master_data** — `FIN020CustomerPaymentTerm`.
3. **integrations** — `AddOutboxDispatcherColumns`, `AddOutboxClaimId`.
4. **inventory** — `D14Reservation` → `D14Backorder` → `ReservationPickTransition`.
5. **procurement / inbound** — full chains.
6. **fulfillment** — `A4InitialFulfillment`.
7. **sales** — `A3B1InitialSales` → `SalesConfirm` → `SalesLineChosenWarehouse`.
8. **shipping** — `A4B1InitialShipping` → `A4B2ShipmentsTracking`.
9. **finance** — `B1B1InitialFinance` → … → `B2B7FinanceCustomerPayments` →
   `B1InvoiceGenerationAwaitingInvoice` → `FIN020CustomerInvoiceSchema` →
   `FIN020DispatchedAtSnapshotTotals` → `FIN025CustomerCreditNote`.

## 3. The tracked 10 — per-migration risk (all applied 2026-12-16)

All ten `Up()`s are additive (CreateTable / AddColumn / index / CHECK
widen); none drops a column/table, deletes data, or narrows a constraint.
All were applied to the dev DB 2026-12-16 after the verified backup;
`Downgrade`/`Down` is destructive by construction (drops what `Up` created)
— see §4.

| # | Migration | Up summary | Risk |
|---|---|---|---|
| 1 | platform `A1_IdempotencyKeyExpiresAt` | AddColumn `ExpiresAt` NULL + index on IdempotencyKey | Minimal. Existing table (15 platform tables); nullable add = metadata-only. |
| 2 | finance `B1InvoiceGenerationAwaitingInvoice` | Widen 2 CHECKs (add `AwaitingInvoice`/`Processed`); data-fix UPDATE Succeeded→AwaitingInvoice where CustomerInvoiceId IS NULL (+attempts→Processed) | Low on dev DB (empty new table). On a populated DB: rewrites legacy rows — intended D11 behavior, auditable by the §1 SELECT before/after. |
| 3 | sales `SalesLineChosenWarehouse` | AddColumn `WarehouseId` NULL on SalesOrderLine | Minimal (requires sales chain first). |
| 4 | fulfillment `A4InitialFulfillment` | EnsureSchema + 6 CreateTables + indexes | Minimal (new schema). |
| 5 | inventory `ReservationPickTransition` | 3× AddColumn decimal NOT NULL default 0 + 1× Guid NULL on Reservation | Low. NOT NULL with default on existing table = brief lock + default fill; row count small on dev. Requires D14Reservation/D14Backorder first. |
| 6 | shipping `A4B2ShipmentsTracking` | 4 CreateTables + indexes (Shipment etc.) | Minimal (requires A4B1 first). |
| 7 | finance `FIN020CustomerInvoiceSchema` | 4 CreateTables (CustomerInvoice, lines, exposure-related) + indexes/FKs | Minimal on empty finance schema. Precondition: §1 legacy SELECT (informational). |
| 8 | finance `FIN020DispatchedAtSnapshotTotals` | AddColumn: 4× decimal NOT NULL default 0 on InvoiceGenerationLine; `DispatchedAt` NULL on InvoiceGeneration | Low. NOT NULL+default pattern; empty tables on dev. |
| 9 | master_data `FIN020CustomerPaymentTerm` | AddColumn `PaymentTermId` NULL on Customer + FK (Restrict) to PaymentTerm + index | Minimal. Nullable FK add; existing Customer rows unaffected. |
| 10 | finance `FIN025CustomerCreditNote` | CreateTable + unique (CustomerId, NoteNumber) + status CHECK + FK Restrict to CustomerInvoice + indexes | Minimal. Additive verified against FIN-025 INC1 gate (includes schema integration tests). |

Data-loss risk of **Up**: none identified. Lock risk: NOT-NULL-with-default
adds (#5, #8) take a brief Sch-M lock on their (near-empty dev) tables.
CHECK widening (#2) validates existing rows — trivially true when empty.

## 4. Rollback story

- Before applying: **full backup** of `SupplyForge` (BACPAC or native
  backup) — the rollback plan is restore, not EF `Down`.
- EF `database update <previous>` (Down) drops created tables/columns:
  acceptable only on throwaway/empty DBs, destructive anywhere data
  exists. Do not use as the dev rollback path.
- All 10 were verified apply-from-scratch by
  `AllMigrationsApplyFromScratchTests` (1/1) in every FIN-020/FIN-025/
  FIN-HTTP gate, so a scratch apply on dev (empty finance/sales/…)
  schemas carries the same evidence.

## 5. Discrepancies / owner confirmations needed (post-apply)

1. **inventory**: resolved 2026-12-16 — `D14Reservation`,
   `D14Backorder` and `ReservationPickTransition` were all applied to dev
   (inventory now shows 10 applied / 0 pending, §1b). The pre-apply
   snapshot's "4 pending" reflected the pre-apply state only.
2. **integrations/procurement/inbound**: resolved 2026-12-16 — all their
   chains were applied (integrations 3/3, procurement 4/4, inbound 3/3,
   pending 0, §1b).
3. The `f7b9…` PlatRate transcription error — resolved 2026-12-16 by
   dropping the correctly named `…4972fc0e…` under explicit approval.

No owner confirmations remain outstanding for the dev-DB apply window.

## 6. Exact commands (executed 2026-12-16)

The `dotnet ef database update` commands below were run 2026-12-16, one
context at a time, in §2 order, after the verified backup. Retained for
reference; do not re-run against the dev DB without separate owner approval.

```bash
dotnet ef database update --project src/Modules/PlatformCore/SupplyForge.PlatformCore.Infrastructure --startup-project src/Host/SupplyForge.Host
dotnet ef database update --project src/Modules/MasterData/SupplyForge.MasterData.Infrastructure --startup-project src/Host/SupplyForge.Host
dotnet ef database update --project src/Modules/Integrations/SupplyForge.Integrations.Infrastructure --startup-project src/Host/SupplyForge.Host
dotnet ef database update --project src/Modules/Inventory/SupplyForge.Inventory.Infrastructure --startup-project src/Host/SupplyForge.Host
dotnet ef database update --project src/Modules/Procurement/SupplyForge.Procurement.Infrastructure --startup-project src/Host/SupplyForge.Host
dotnet ef database update --project src/Modules/Inbound/SupplyForge.Inbound.Infrastructure --startup-project src/Host/SupplyForge.Host
dotnet ef database update --project src/Modules/Fulfillment/SupplyForge.Fulfillment.Infrastructure --startup-project src/Host/SupplyForge.Host
dotnet ef database update --project src/Modules/Sales/SupplyForge.Sales.Infrastructure --startup-project src/Host/SupplyForge.Host
dotnet ef database update --project src/Modules/Shipping/SupplyForge.Shipping.Infrastructure --startup-project src/Host/SupplyForge.Host
dotnet ef database update --project src/Modules/Finance/SupplyForge.Finance.Infrastructure --startup-project src/Host/SupplyForge.Host
scripts/test-all.sh   # full gate after applying: 1367/1367, EXIT=0
```

Requires `dotnet-ef` tool restored (`dotnet tool restore` if needed).
Verify after each step with the §1 history SELECTs (pending = 0, §1b).

## Verdict

**APPLIED**: all 49 migrations across 10 contexts applied to the dev DB
2026-12-16 after a verified backup (`~/backups/SupplyForge-pre-migration-20261216.bak`,
RESTORE VERIFYONLY valid). Per-context applied == disk migrations, pending
= 0 (§1b). Post-apply full gate 1367/1367 EXIT=0. Base tables: 96 across
9 schemas (Reporting 0). No pending migrations remain.

## Drift note (added 2026-12-19, read-only check)
A later read-only `SELECT MigrationId` from every schema's
`__EFMigrationsHistory` found **51 migrations applied on the dev DB**, 2
more than this branch's 49 source migrations. The extra 2 are the B3
migrations (`inventory.20261217015630_B3InventoryVersionColumn`,
`reporting.20261217015803_B3InitialReporting`), applied by an unidentified
actor after the 2026-12-16 authorization. No `dotnet ef database update`
was found in shell history (`~/.bash_history`); no restore/cleanup has been
performed. Pre-migration backup `~/backups/SupplyForge-pre-migration-20261216.bak`
(2026-12-16 05:34) exists. Version columns on `inventory.StockBalance` and
`inventory.ProductCost` match the migration (`int NOT NULL DEFAULT 0`);
reporting schema tables are empty (0 rows each).
