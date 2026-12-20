SUPERSEDED — historical (archived 2026-12-19); current state: docs/HANDOFF.md §2

# FULFILL-1 Plan — Fulfillment module, pick/pack/dispatch (A4)

Owner approvals 2026-12-10 (Decision Register): (a) new Fulfillment module mirroring Sales
layout; (b) ONE initial Fulfillment migration + ONE additive migration elsewhere;
(c) PRD P1A pick/pack/dispatch incl. SAL-051, INV-024, D-14 §12.15. PART 0 verdict:
Finance 2627 retry is insert-or-get (re-read after Clear, 1 retry, 2627/2601 only);
gated proof `MOD_12_Integration_ConcurrentFirstReserve_...` (commit `4aeebe4`).

## Scope IN (P1A)
FUL-001 order per (SO, warehouse) · FUL-002 statuses · FUL-003 priority/due+late ·
FUL-010 pick list (Storage→Staging on confirm) · FUL-011 claim · FUL-012 confirm
(scan/manual = same command; wrong product/location rejected) · FUL-013 short pick
(remainder→backorder) · FUL-014 picked-reserved in Staging · FUL-020 pack verify ·
FUL-021 package data · FUL-022 slip data · FUL-030/031/032/033/034-data/035 dispatch
(consume-on-dispatch, TXN1 stock+outbox `ShipmentDispatched`) · FUL-040 cancel-after-pick
return to Storage · SAL-051 guard (Sales cancel blocked once picking started) ·
INV-024 picked quantities · INV-026 consume picked at dispatch · SAL-031 status advance.

## Scope OUT (reason)
FUL-004 hold (P2) · FUL-015 wave (P3) · FUL-041 workload (P2) · label/slip/note print
rendering (P2; data returned) · FUL-036…038 (P1B) · SAL-061 (blocked OD-05/ADR-019) ·
SHP-010 shipment row + SHP-011…032 (Shipping command needs its own migration — budget
allows one elsewhere, used by Inventory; dispatch emits outbox with DispatchId for the
later TXN2) · INV-027 expiry (P2) · ADR-007/B-12-dependent items (none in P1A path).

## Entities (`fulfillment` schema, own DbContext, BRN-010 branch filter)
FulfillmentOrder(Id, SalesOrderId, BranchId, WarehouseId, Status, RequestedDelivery?,
AssignedUserId?, Created/Updated, RowVersion; UQ(SalesOrderId,WarehouseId)) ·
FulfillmentLine(Id, FulfillmentOrderId, SalesOrderLineId, Product, Warehouse, Location,
LocationCode snapshot, QtyReserved, QtyPicked, QtyShort, ShortReason?) ·
Package(Id, FulfillmentOrderId, BranchId, Code, WeightKg?, Length/Width/HeightCm?) ·
PackageLine(Package, SalesOrderLine, Product, Qty) · Dispatch(Id=DispatchId,
FulfillmentOrder, SO, Branch, Customer snapshot, CarrierId?, Tracking?, DispatchedAt/By,
Status="Dispatched") · DispatchLine(SOndLine, Product, Qty). Qty CHECKs > 0.

## State machine (FUL-002)
Pending→Released→Picking→Picked→Packing→Packed→Ready for Dispatch→Dispatched;
Cancelled from Pending/Released/Picking/Picked/Packing (FUL-040 returns picked goods).
Illegal transitions fail closed naming the FUL id. SAL-031: Confirmed→In Fulfillment
(first pick)→Partially Shipped→Shipped (all reserved dispatched, none active unpicked).

## Cross-module calls (contracts only, MOD-1/2/9)
Inventory: `IReservationQuery` (new read) + `IReservationCommand.PickAsync/
ReturnPickedAsync/ConsumePickedAsync` (new; ConsumeAsync refactored to picked-only).
One additive Inventory migration: `Reservation.PickedQty` + `StagingLocationId`.
MasterData: `ILocationQuery.GetLocationsByWarehouseAsync` (new read; staging pick,
code-sorted pick list) · Sales: `ISalesOrderQuery` (read) + `ISalesOrderStatusCommand`
(new write, no migration) · Shipping: `ICarrierQuery` (validate carrier) + outbox
`ShipmentDispatched` (existing B1 consumer payload: DispatchId/SO/Branch/Customer).
No cross-module DbContext access anywhere.

## Pick transition (INV-024, §12.15)
Reserve 5 → pick 3: Storage OnHand 2 / Reserved 2, Staging OnHand 3 / Reserved 3,
Reservation Qty=5 PickedQty=3 Status=PartiallyPicked (available=0). Moves post via
poster TransferOut/TransferIn (consumeReservation) under sorted balance locks;
Reserved cache splits storage/staging; Reconcile sums (Qty−PickedQty)@storage +
PickedQty@staging. Short pick: remainder Qty→new pending Backorder (same Priority),
allocator then runs FIFO. Release with PickedQty>0 fails closed (FUL-040 first).

## Increments
0 PART0 done (`4aeebe4`). 1 skeleton+schema+migration+DI+arch tests · 2 create/claim
from reservations (idempotent, branch fail-closed) · 3 pick/short/return + §12.15 +
concurrency, Inventory refactor, 3× runs · 4 pack+dispatch TXN1/outbox/SO status ·
5 HTTP endpoints (`fulfillment.*` perms, admin-only grant = agent default, TD-11 pattern).
Each: tests (req IDs, real SQL) → VERIFY (build/format/arch/touched suites/migrations/
test-all 0 fail/leaks 0) → checkpoint commit. HANDOFF only in final docs commit.
