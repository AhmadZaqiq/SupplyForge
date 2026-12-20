SUPERSEDED — historical (archived 2026-12-19); current state: docs/HANDOFF.md §2

# SHIP-1 Plan — P1 Shipping (SHP-010…032)

Owner approvals 2026-12-11 (Decision Register): (a) P1 Shipping consuming
Fulfillment `ShipmentDispatched` (idempotent consumer, MOD, contracts only);
(b) ≤2 additive file-only migrations, never applied to dev DB; (c) PRD P1 HTTP
endpoints, existing permission pattern, most-restrictive grants (agent default).
Not approved: OD-05/ADR-019, ADR-007, B-12 dependents; real carrier calls;
package changes; merge to main; applying migrations.

## In scope (PRD §5.8 marks P1/P1A)
- SHP-010 one Shipment per DispatchId (post-commit via outbox consumer);
  multiple shipments per Sales Order allowed.
- SHP-011 manual tracking number entry.
- SHP-013 estimated/actual shipping cost + bill-customer/expense flag (no GL).
- SHP-014 statuses: Created, Label Ready, Picked Up, In Transit,
  Out for Delivery, Delivered, Delivery Failed, Returned, Exception, Cancelled.
- SHP-020 tracking events (time, location, carrier code, mapped status).
- SHP-021 manual updates in P1; duplicates/out-of-order idempotent.
- SHP-022 carrier-specific → common status mapping table.
- SHP-023 exception when past expected date / no update beyond window; notify
  (agent default: Exception status + audit + `ShipmentException` outbox event;
  no background worker in P1).
- SHP-030 manual delivery confirmation with proof (name, time, reference).
- SHP-031 DeliveryConfirmed → SO Delivered when all shipments delivered
  (Sales contract only; extend its legal transitions Shipped→Delivered).
- SHP-032 failed delivery: reason + retry date or return.
- Business rules: no Delivered without evidence; no cancel after pickup;
  shipping cost never changes stock value.
- SHP-001 carrier master: already built (verify-only; seed its permission).

## Out of scope (defer + record)
SHP-002/003/012/024/033 (P2/P3), SHP-034 (P3); automated carrier adapters,
webhooks, polling, rate quotes, customer milestone emails (P2); real external
carrier calls (breaks approval (c) exclusion — stub/adapter boundary only if
PRD forces one; it does not for manual P1); OD-05/ADR-019 (SAL-061), ADR-007,
B-12 dependents.

## Entities (Shipping schema `shipping`; ONE additive migration, file-only)
- `Shipment` (branch root, filtered): DispatchId UNIQUE, SalesOrderId,
  BranchId, CustomerId, FulfillmentOrderId, CarrierId?, TrackingNumber?,
  Status, DispatchedAt, ExpectedDeliveryDate?, EstimatedCost?/ActualCost?
  (18,2), BillToCustomer, DeliveredAt?, ProofName?, ProofReference?,
  FailureReason?, NextRetryDate?, CancelReason?, ExceptionReason?, RowVersion.
- `ShipmentLine`: ShipmentId, SalesOrderLineId, ProductId, Qty (18,4).
- `TrackingEvent` (branch root w/ denormalized BranchId): ShipmentId,
  OccurredAt, Location?, CarrierCode, CarrierStatusCode, MappedStatus.
  Unique (ShipmentId, OccurredAt, CarrierCode, CarrierStatusCode).
- `CarrierStatusMapping` (company-wide): CarrierCode ('*' = global fallback),
  CarrierStatusCode, CommonStatus. Unique (CarrierCode, CarrierStatusCode).

## State machine (SHP-014)
Created → LabelReady → PickedUp → InTransit → OutForDelivery → Delivered.
DeliveryFailed from InTransit/OutForDelivery → retry (InTransit/OutForDelivery)
or Returned (terminal). Exception from any non-terminal (resumable by rank).
Cancelled only before PickedUp. Tracking events move status forward by rank
only; out-of-order older events are recorded, never regress status.
Agent default: Delivered only via confirm-delivery with proof (events mapping
to Delivered are rejected in P1 manual mode).

## Event contract (existing, unchanged)
`ShipmentDispatched` v1 payload {DispatchId, SalesOrderId, BranchId, CustomerId,
CarrierId?, TrackingNumber?, FulfillmentOrderId, Lines[{SalesOrderLineId,
ProductId, Qty}]}. New Host consumer `ShippingDispatchedConsumer` →
`ShipmentService.CreateFromDispatchAsync`; idempotency key
`shipment:create:{DispatchId}`, hash over canonical payload: identical replay
returns existing shipment; conflicting payload throws (poison → retry →
dead-letter per OUT-03); unsupported version throws. System scope in worker.

## Increments (checkpoint each, green only)
1. Entities + DbContext branch filter + ONE file-only Shipping migration +
   CreateFromDispatch + IShipmentQuery + Host consumer + DI. Tests: duplicate
   event = one shipment; conflicting payload rejected; unsupported version
   rejected; branch-scoped reads/writes. Then Shipping+Fulfillment ×3.
2. Lifecycle: SetTrackingNumber (SHP-011/023 expected date), RecordTrackingEvent
   (020/021/022) + mapping upsert, ConfirmDelivery (030/031), DeliveryFailure
   (032), Cancel (no-after-pickup), SetShippingCost (013),
   DetectOverdueExceptions (023). Sales switch +Shipped→Delivered (no migration).
3. HTTP endpoints + policies + `ShippingSeed` (carrier.manage + shipment codes,
   CompanyAdministrator-only agent default) + HttpAuthMatrixTests rows.
4. Remainder fitting the P1 list within budget; else defer + record.
