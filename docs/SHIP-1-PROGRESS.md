# SHIP-1 Progress — SupplyForge

Slice: **A4 Shipping P1** (PRD §11). Created: 2026-12-11 (SHIP-1).
Authority: PRD (`docs/prd/05-08-shipping-SHP.md`, `docs/prd/11-delivery-plan.md`
A4 row) + `docs/_archive/SHIP-1-PLAN.md` + `docs/Decision Register.md` SHIP-1 owner
approvals (2026-12-11) + accepted ADRs. This file tracks increment status only;
it is not a requirements source.
**Active agent:** none · **Last handoff:** 2026-12-11 (SHIP-1 complete; PART 0
`5879cd6`, plan `96d82ef`, INC1 `67d85db`, INC2 `4b99fd3`, INC3 `ba08599`,
INC4 `a46f7ab`, docs commit carries this file)

**Files read before planning:** `AGENTS.md` (root + always-on library rules),
`docs/HANDOFF.md` §2, `docs/Decision Register.md`, `docs/prd/05-08-shipping-SHP.md`,
`docs/prd/11-delivery-plan.md`, `docs/A4-PROGRESS.md` (FULFILL-1 evidence incl.
the `ShipmentDispatched` v1 payload contract). Predecessor slices: FULFILL-1
(A4 Fulfillment P1, complete) produced the dispatch handoff this slice consumes.

---

## Owner approvals (2026-12-11, Decision Register)

(a) Implement P1 Shipping — SHP-010 shipment record + SHP-011…032 as the PRD
marks P1 — consuming Fulfillment's `ShipmentDispatched` outbox event
(idempotent consumer, MOD rules, contracts only). (b) Up to TWO additive
file-only migrations (Shipping, plus one other module only if strictly needed),
never applied to the dev DB. (c) HTTP endpoints the PRD requires for P1
shipping, existing permission/policy pattern, role grants most restrictive
(TD-11 pattern) recorded as agent default. NOT approved: anything depending on
OD-05/ADR-019, ADR-007, or B-12 (skip + record); real carrier/external API calls
(existing Integrations contracts only); package changes; merge to main;
applying migrations.

Migration budget use: ONE Shipping migration
`20261211112326_A4B2ShipmentsTracking` (file-only, never applied to the dev DB).
The second slot (one other-module migration) was not needed.

---

## PART 0 — HANDOFF rotation + throwaway-DB hardening (`5879cd6`)

HANDOFF §2 rotated 117 → 38 lines (closed-slice bullets moved verbatim into
`docs/HANDOFF-ARCHIVE.md`). Throwaway-DB flake root-caused and fixed
(test-infra only, all 9 `ThrowawayDatabase.cs` copies): `CREATE DATABASE` /
`BACKUP` ran at the default 30s SqlCommand timeout under parallel load; now
120s command timeout + retry ×3 on `SqlException` with cleanup between
attempts. Proof: `test-all.sh` exit 0 twice in a row (1165/1165), leaks 0→0.

## Register + plan (`96d82ef`)

SHIP-1 owner approvals + PART 0 rows recorded in `docs/Decision Register.md`;
`docs/_archive/SHIP-1-PLAN.md` written (80 lines: in/out scope, entities, state machine,
event contract, increments).

## INC1 — shipment record from `ShipmentDispatched` (`67d85db`)

Domain: `ShipmentStatus` (Created=0 … Cancelled=9), `Shipment`, `ShipmentLine`,
`TrackingEvent`, `CarrierStatusMapping`; contracts `IShipmentQuery`. Shipping
schema gains 4 tables via file-only `20261211112326_A4B2ShipmentsTracking`
(4 `CreateTable` + 8 `CreateIndex`; drops only in Down). `Shipment.DispatchId`
UNIQUE (SHP-010 idempotency anchor).
`ShipmentService.CreateFromDispatchAsync`: payload version guard (v1), key
`create:{DispatchId}`, canonical-payload hash, insert-or-get on 2627/2601 —
duplicate delivery returns the existing shipment unchanged, conflicting payload
for the same DispatchId throws. Host `ShippingDispatchedConsumer`
(`EventType = "ShipmentDispatched"`) registered as a second consumer on the
event (Finance B1 invoice generation unaffected). Tests (6, real SQL):
persist, duplicate-delivery = one row, conflicting payload rejected,
unsupported version poison, BRN-012 branch invisibility, multiple shipments
per Sales Order. Verify: Shipping 12/12, Architecture 22/22, scratch 1/1,
`test-all.sh` 1171, leaks 0.

## INC2 — lifecycle, tracking, delivery (`4b99fd3`)

`ShipmentService.Lifecycle.cs`: `SetTrackingNumberAsync` (SHP-011),
`RecordTrackingEventAsync` (SHP-020/021/022 — duplicate by natural tuple,
exact-then-`"*"` carrier mapping, unmapped code fails closed, forward-rank-only
advance, event-mapped Delivered/Cancelled rejected in P1),
`ConfirmDeliveryAsync` (SHP-030/031 — proof required; identical replay no-op;
advances Sales to Delivered only when all non-cancelled shipments of the order
are Delivered, via `ISalesOrderStatusCommand` with legal `(Shipped, Delivered)`
transition), `RecordDeliveryFailureAsync` (SHP-032 — reason + retry date xor
returned), `CancelShipmentAsync` (SHP-014 — only before pickup).
`ShipmentService.Admin.cs`: `SetShippingCostAsync` (SHP-013),
`UpsertCarrierStatusMappingAsync` (SHP-022), `DetectOverdueExceptionsAsync`
(SHP-023 — expected date passed or no update >7 days while PickedUp…OutForDelivery
→ Exception + audit + `ShipmentException` outbox v1). Tests: 13 lifecycle +
`SAL_031_SHP_031_AdvanceToDelivered_LegalOnlyFromShipped` (Fulfillment).
Verify: Shipping 25/25, Fulfillment 21/21, Sales 34/34, Architecture 22/22,
`test-all.sh` 1185, leaks 0.

## INC3 — HTTP surface (`ba08599`)

15 endpoints under `/api/v1/shipping`: carriers POST/PUT
(`shipping.carrier.manage`) and GET{id} (`shipping.shipment.read`); GET
shipment{id}, GET shipments/by-sales-order/{salesOrderId}, GET
shipments/{id}/timeline, GET carrier-status-mappings (read policy);
POST tracking-number, POST tracking-events, POST confirm-delivery, POST
delivery-failure, POST cancel, POST costs, POST detect-overdue (sweep),
POST carrier-status-mappings (manage policy). Shipment creation stays
consumer-only (no POST shipment endpoint — SHP-010 is event-driven). `ShippingSeed` grants
`shipping.shipment.read` / `shipping.shipment.manage` (+ existing
`shipping.carrier.manage`) to Company Administrator only. `HttpAuthMatrixTests`
+15 rows. Verify: SEC-13+INT-052 segment 96/96, Architecture 22/22,
`test-all.sh` 1230, leaks 0.

## INC4 — SHP-023 notify leg (`a46f7ab`)

Host `ShipmentExceptionNotificationConsumer` consumes `ShipmentException` v1
({Id, SalesOrderId, BranchId, Reason, DetectedAt}) and raises a broadcast
in-app notification via `NotificationRaiseService` (store write commits before
any delivery side-channel, MOD-TXN-02) titled
`Shipment {id} flagged Exception`, linking to the shipment endpoint. No
migration needed. Test `SHP_023_ShipmentExceptionConsumer_RaisesBroadcastNotification`
(real SQL throwaway DB). Verify: build 0 errors, format 0, `test-all.sh`
**exit 0 — 1231/1231** (18 projects). One orphaned throwaway DB from a timed-out
first full-suite attempt was dropped via `cleanup-throwaway-dbs.sh --apply`;
final leak count 0.

---

## Requirements coverage (PRD P1A)

| ID | Status | Evidence |
|---|---|---|
| SHP-001 | Complete | `Carrier` master + service/query (pre-SHIP-1, migration `A4B1InitialShipping`); P1 form is manual carrier — no credential fields exist, so "credentials encrypted when present" is vacuous until automated adapters (P2) |
| SHP-010 | Complete | `Shipment` row per DispatchId, UNIQUE anchor, idempotent consumer (INC1); multiple shipments per Sales Order allowed |
| SHP-011 | Complete | Manual tracking number (+ expected delivery date) (INC2) |
| SHP-013 | Complete | Estimated/actual shipping cost recorded; flag only, never touches stock value (INC2) |
| SHP-014 | Complete | 10-status machine Created…Cancelled (INC1/INC2) |
| SHP-020 | Complete | Tracking events → timeline query (INC2) |
| SHP-021 | Complete | Manual updates P1; duplicates/out-of-order idempotent (INC2) |
| SHP-022 | Complete | Carrier-specific → common status mapping table + upsert (INC2) |
| SHP-023 | Complete | Overdue sweep → Exception + audit + `ShipmentException` event + notification (INC2 + INC4) |
| SHP-030 | Complete | Manual delivery confirmation with proof (INC2) |
| SHP-031 | Complete | SO → Delivered when all non-cancelled shipments Delivered (INC2) |
| SHP-032 | Complete | Failed delivery: reason + retry date xor return (INC2) |

P2 (SHP-002, SHP-003, SHP-012, SHP-024, SHP-033) and P3 (SHP-034) unchanged —
not in owner-approved scope.

## Agent defaults (owner review)

1. **Permissions**: all shipping codes Company-Administrator-only (TD-11):
   existing `shipping.carrier.manage`, new `shipping.shipment.read`,
   `shipping.shipment.manage`.
2. **HTTP**: `Idempotency-Key` mandatory on POSTs (missing/blank → 400
   `validation_failed`) except the overdue sweep endpoint; error mapping
   404 `not_found` / 403 `forbidden` / 400 `validation_failed` / 409 `conflict`.
3. **Delivery**: Delivered only via confirm-delivery with proof (SHP-030);
   tracking-event-mapped Delivered/Cancelled rejected in P1.
4. **Tracking**: forward-rank-only status advance; out-of-order events recorded
   without regression; duplicates detected by natural tuple.
5. **SHP-023**: overdue = Exception + audit + `ShipmentException` outbox v1 +
   broadcast notification; no background worker in P1 (sweep is a POST
   endpoint); no-update window 7 days; crash-redelivery may duplicate the
   broadcast notification (no dedupe key in the store contract — accepted P1).
6. **Shipping cost**: null = unchanged; >2 decimal places rejected; never
   changes stock value.
7. **Cancel**: only before pickup (rank ≤ LabelReady); an Exception shipment
   must resume via a tracking event before it can be cancelled.

## Deferred / skipped (recorded, not implemented)

- **P2**: SHP-002 manual rate tables, SHP-003 default carrier, SHP-012 rate
  quotes, SHP-024 customer milestone emails, SHP-033 return inspection path;
  automated carrier adapters, webhook/polling intake (SHP-021 P2 legs).
- **P3**: SHP-034 carrier claims.
- **Blocked dependents** (not approved): OD-05/ADR-019 (SAL-061), ADR-007
  approval engine, B-12 permission-matrix expansion, FIN-020 brief.
- **Branch**: `fix/d14-inert-by-default` not merged to main (not approved).

## Dev-DB pending migrations (read-only enumeration, 2026-12-11)

Read-only check of the dev DB `SupplyForge` (`__EFMigrationsHistory` per
schema, SELECT only): 45 migration files on disk, 15 applied on the dev DB,
**30 pending**. Schemas `finance`, `fulfillment`, `inbound`, `procurement`,
`sales`, `shipping` do not exist on that DB at all. Nothing was applied during
SHIP-1; the dev DB is not a migration target without separate owner approval.

Applied on dev DB: integrations `InitialIntegrations`; inventory
`A1InventoryLedger`, `A1TransferOrchestration`, `A1_UnitCostPrecision`,
`A1_ReplenishmentAvailability`, `A1_StockMovementAuditing`,
`A1_ReplenishmentIndexes`; master_data `A1InitialMasterData`,
`A1ProductCatalogue`, `A1PartnersSharedMaster`, `A1WarehousesLocations`;
platform `InitialPlatformCore`, `AddNotificationDeliveryState`,
`A1_IdempotencyKeyUpdatedAt`, `A1_UserIsCompanyWide`.

Pending (30):

| Module | Pending migrations |
|---|---|
| platform (1) | `A1_IdempotencyKeyExpiresAt` |
| integrations (2) | `AddOutboxDispatcherColumns`, `AddOutboxClaimId` |
| inventory (4) | `A2B3AdjustmentApprovalColumns`, `D14Reservation`, `D14Backorder`, `ReservationPickTransition` |
| procurement (4) | `A2B1InitialProcurement`, `A2B2ProcurementRfqQuotePo`, `A2B5PurchaseOrderExpectedDateHistory`, `A2B7PurchaseOrderLineTolerancePercent` |
| inbound (3) | `A2B6InboundGoodsReceiptLineIsMatched`, `A2B10InboundDiscrepancies`, `A2B11InboundSupplierReturns` |
| finance (10) | `B1B1InitialFinance`, `B1B2FinanceReconciliationReport`, `B2B1FinanceSupplierInvoices`, `B2B2FinanceSupplierInvoiceLineMatch`, `B2B3FinanceCreditNotes`, `B2B4FinanceSupplierPayments`, `B2B5FinanceSupplierReturnExpectation`, `B2B6FinanceCreditExposure`, `B2B7FinanceCustomerPayments`, `B1InvoiceGenerationAwaitingInvoice` |
| sales (3) | `A3B1InitialSales`, `SalesConfirm`, `SalesLineChosenWarehouse` |
| fulfillment (1) | `A4InitialFulfillment` |
| shipping (2) | `A4B1InitialShipping`, `A4B2ShipmentsTracking` |

Of these, 6 are the approval-tracked file-only set carried in HANDOFF §2:
`A1_IdempotencyKeyExpiresAt`, `B1InvoiceGenerationAwaitingInvoice`,
`SalesLineChosenWarehouse`, `A4InitialFulfillment`,
`ReservationPickTransition`, `A4B2ShipmentsTracking`. The remaining 24 predate
SHIP-1 and are tracked here for the first time.

## Verification summary (SHIP-1)

| Check | Result |
|---|---|
| Build | 0 errors (16 pre-existing NU1903 audit warnings) |
| `dotnet format --verify-no-changes` | exit 0 |
| ArchitectureTests | 22/22 every increment |
| `scripts/test-all.sh` (18 projects) | exit 0 — **1231/1231** at INC4 (baseline 1165 → +66) |
| `AllMigrationsApplyFromScratchTests` | 1/1 (incl. `A4B2ShipmentsTracking`) |
| Leaked throwaway DBs | 0→0 every increment (1 orphan from a timed-out run dropped `--apply` at INC4, final 0) |
| Migrations applied to dev DB | none (file-only; throwaway test DBs only) |
