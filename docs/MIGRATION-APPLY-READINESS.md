# Migration Apply Readiness — dev DB (read-only audit, 2026-12-16)

> **STATUS UPDATE 2026-12-16: APPLIED.** Owner authorized dev-DB apply
> (2026-12-16 message + Register entry). Verified backup taken first
> (`~/backups/SupplyForge-pre-migration-20261216.bak`, RESTORE VERIFYONLY
> valid). All pending migrations applied per context in §2 order — 34
> this session (platform 1, master_data 1, integrations 2, inventory 4,
> procurement 4, inbound 3, fulfillment 1, sales 3, shipping 2, finance
> 13); every context history now shows its full disk list (49 total).
> Legacy check (Succeeded without CustomerInvoiceId) = 0. Post-apply
> full gate: 1367/1367 EXIT=0. Sections below are the pre-apply audit.

**Nothing was applied by this audit.** All dev-DB statements below are
`SELECT`s run 2026-12-16 against `SupplyForge` (localhost,1433).

## 1. Verified dev-DB state

Applied (per `[schema].[__EFMigrationsHistory]`):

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

Total pending on the dev DB: **32**. The owner-tracked "10" are the
approval-gated file-only set (§3); the rest are earlier module chains that
were built and verified against throwaway DBs but never applied to dev.
`inventory` disk count is 10 files; applied history ends at
`A1_ReplenishmentIndexes`, so 4 are pending (see §5.1).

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

## 2. Recommended apply order (per-context chains are independent)

Apply module by module; each `database update` applies that context's
pending chain in timestamp order. Suggested sequence (lowest blast
radius first; finance last because FIN-HTTP now exercises it):

1. **platform** — `A1_IdempotencyKeyExpiresAt` (only pending).
2. **master_data** — `FIN020CustomerPaymentTerm` (only pending; FK target
   `PaymentTerm` exists from A1PartnersSharedMaster).
3. **integrations** — AddOutboxDispatcherColumns, AddOutboxClaimId
   (untracked by the 10; needed for outbox completeness — owner to confirm).
4. **inventory** — D14Reservation → D14Backorder → ReservationPickTransition.
5. **procurement / inbound** — full chains (not in tracked-10; confirm scope).
6. **fulfillment** — `A4InitialFulfillment` (creates schema+tables).
7. **sales** — A3B1InitialSales → SalesConfirm → SalesLineChosenWarehouse.
8. **shipping** — A4B1InitialShipping → A4B2ShipmentsTracking.
9. **finance** — B1B1InitialFinance → B1B2… → B2B7FinanceCustomerPayments →
   B1InvoiceGenerationAwaitingInvoice → FIN020CustomerInvoiceSchema →
   FIN020DispatchedAtSnapshotTotals → FIN025CustomerCreditNote.
   Precondition run before step 9: the SELECT in §1 + a full DB backup.

## 3. The tracked 10 — per-migration risk

All ten `Up()`s are additive (CreateTable / AddColumn / index / CHECK
widen); none drops a column/table, deletes data, or narrows a constraint.
Rollback (`Down`) is destructive by construction (drops what Up created)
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

## 5. Discrepancies / owner confirmations needed

1. **inventory**: HANDOFF tracks only ReservationPickTransition as
   file-only pending, but dev history also lacks
   A2B3AdjustmentApprovalColumns, D14Reservation and D14Backorder —
   confirm whether those were applied to some other DB or are simply
   also pending (apply order §2 handles either way).
2. **integrations/procurement/inbound** pending chains are outside the
   tracked-10; confirm whether the apply window includes them.
3. The `f7b9…` PlatRate transcription error (see FIN-HTTP final
   report) — resolved 2026-12-16 by dropping the correctly named
   `…4972fc0e…` under explicit approval.

## 6. Exact commands (owner-run, after backup)

Run from repo root, one context at a time, in §2 order. `<PROJECT>` =
module Infrastructure csproj; startup is always the Host.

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
scripts/test-all.sh   # full gate after applying
```

Requires `dotnet-ef` tool restored (`dotnet tool restore` if needed).
Verify after each step with the §1 history SELECTs.

## Verdict

**READY, with sequence**: all 10 tracked Ups are additive and
scratch-verified; dev-DB legacy precondition is empty by construction.
Apply per §2 with backup first; resolve §5.1/§5.2 confirmations before
the window.
