# A4 Progress — SupplyForge

Slice: **A4 Fulfillment P1** (PRD §11). Created: 2026-12-11 (FULFILL-1).
Authority: PRD (`docs/prd/05-07-fulfillment-FUL.md`, `05-08-shipping-SHP.md`,
`05-06-sales-SAL.md`) + `docs/D-14-RESERVATION-DECISION-BRIEF.md` §12.15 +
`docs/_archive/FULFILL-1-PLAN.md` + accepted ADRs. This file tracks increment status only;
it is not a requirements source.
**Active agent:** none · **Last handoff:** 2026-12-11T05:04:39Z (FULFILL-1 complete;
PART 0 `4aeebe4`, INC1 `c02e2f6`, INC2 `08b64d0`, INC3 `744b932`, INC4 `4b51ab1`,
INC5 `9bdf344`, docs commit carries this file)

**Files read before planning:** `AGENTS.md` (root), `docs/HANDOFF.md` §2,
`docs/Decision Register.md`, `docs/prd/05-07-fulfillment-FUL.md`,
`docs/prd/05-08-shipping-SHP.md`, `docs/prd/05-06-sales-SAL.md` (SAL-031/051),
`docs/prd/11-delivery-plan.md` (A4), `docs/D-14-RESERVATION-DECISION-BRIEF.md`
§12.15, `docs/A3-PROGRESS.md`, `docs/_archive/FULFILL-1-PLAN.md`, Inventory reservation
contracts/services, Sales order service. Library files: none opened this slice —
the always-on rules in `my-ai-knowledge/AGENTS.md` (already loaded) cover this work.

---

## Owner approvals (2026-12-10, Decision Register)

(a) Create Fulfillment module `src/Modules/Fulfillment` (own DbContext + schema,
MOD rules, arch tests). (b) ONE initial file-only Fulfillment migration + at most
ONE additive file-only migration in another module if strictly needed — never
applied to the dev DB. (c) Implement PRD pick/pack/dispatch P1 scope not depending
on OD-05/ADR-019, ADR-007, or B-12, in checkpointed increments with full autonomy
incl. commits. Not approved: package changes, merge to main, carrier/external
integrations beyond existing contracts, HTTP endpoints beyond PRD P1.

Migration budget use: Fulfillment initial `20261210235054_A4InitialFulfillment`;
the one other-module slot went to Inventory `20261211013139_ReservationPickTransition`
(pick quantities — strictly needed for INV-024). The Shipping shipment entity
(SHP-010) would need a second other-module migration, so it is **deferred**;
dispatch hands off via the `ShipmentDispatched` outbox event only (FUL-032).

Module layout follows the existing module pattern (Sales/Inventory):
Domain + Contracts + Infrastructure projects, command service in Infrastructure,
no separate Application project.

---

## PART 0 — Finance 2627 retry audit (commit `4aeebe4`)

Verdict: the D14-ACCEPT-1 conservative 2627 retry in `CreditExposureService` is
**insert-or-get**, not a blind retry. On the FIRST concurrent first-reservation
(unique violation 2627/2601 only), it clears the change tracker, re-reads the
winner's committed row, refreshes limit/blocked state, re-validates, then upserts
and saves under guard; the audit write follows the guarded save so a retry cannot
duplicate it. Non-2627/2601 errors propagate. Proven by the gated test
`MOD_12_Integration_ConcurrentFirstReserve_UniqueViolation_RetriesAsInsertOrGet`
(EF `SaveChangesInterceptor` latch forcing the race deterministically). No
production change. Finance Integration: 80/80.

## INC1 — module skeleton (`c02e2f6`)

Three projects + `tests/Fulfillment.IntegrationTests`. Entities
`FulfillmentOrder/FulfillmentLine/Package/PackageLine/Dispatch/DispatchLine`
(schema `fulfillment`, branch-filter roots, uniques, precision 18,4, checks);
status machine `Pending→Released→Picking→Picked→Packing→Packed→Ready for
Dispatch→Dispatched` + `Cancelled`; permission codes in Contracts
(`fulfillment.read`, `fulfillment.pick.execute`, `fulfillment.dispatch.execute`);
Host DI + ambient enlistment; arch-test DbContext exemption; file-only initial
migration (never applied to dev DB). Verify: build 0 errors, format 0,
Architecture 22/22, Fulfillment 2/2, scratch 1/1, test-all 1112, leaks 0.

## INC2 — pick-task creation + claim (`08b64d0`)

`IReservationQuery` (Inventory contract, active reservations, Priority order);
MasterData `ILocationQuery.GetLocationsByWarehouseAsync`; Sales status codes
mirrored in Sales.Contracts (Fulfillment must not reference Sales Domain).
`CreateFromSalesOrderAsync` (FUL-001: Confirmed/InFulfillment/PartiallyShipped,
one order per warehouse, pick list in location-path order FUL-010, idempotent
existing-order return); `ClaimAsync` (FUL-011 Pending→Released, same user
re-claim no-op, other user fails closed). `IFulfillmentQuery` +
`HasPickingStartedAsync` (SAL-051 read side).

## INC3 — INV-024 pick transition + short-pick (§12.15) (`744b932`)

`Reservation` gains `PickedQty/ConsumedQty/ShortQty/StagingLocationId` +
`UnpickedQty` (additive migration, file-only). Pick moves quantities
Storage→Staging via `PickAsync` under the (Product, Warehouse, Location) global
lock order; on-hand leaves stock at **dispatch**, not pick (INV-026). Short-pick
releases the remainder to FIFO backorder (FUL-013). `ReturnPickedAsync` (FUL-040)
moves Staging→Storage; release with picked qty fails closed. Reconcile sums
storage/staging Reserved separately. Tests: §12.15 split leg
(`INV_024_Integration_PickTransition_PickedUnpickedSplit_12_15`), concurrent-pick
bound, short-pick backorder, return-picked, release-with-picked fails closed.
Verify: Inventory Integration 194/194 ×3, Fulfillment 15/15 ×3, test-all 1130.

## INC4 — pack, dispatch TXN1, Sales status, SAL-051 guard (`4b51ab1`)

- **Pack** (FUL-020/021): packages from picked goods, `PKG-…` codes, quantities
  verified against picked-but-unpacked stock; order Picked→Packing→Packed.
- **Dispatch** (FUL-030…035, TXN1/FUL-032): fails closed when reservation is
  disabled or the outbox writer is unavailable; carrier validated via
  `ICarrierQuery` when supplied (FUL-030); partial dispatch supported (FUL-033);
  consumes picked-reserved per line through Inventory (INV-026) in the same
  ambient TXN as the Dispatch rows, the Sales status advance (SAL-031) and the
  `ShipmentDispatched` outbox v1 payload `{DispatchId, SalesOrderId, BranchId,
  CustomerId, CarrierId, TrackingNumber, FulfillmentOrderId, Lines[]}` consumed
  by B1 invoice generation.
- **Sales**: `ISalesOrderStatusCommand.AdvanceFulfillmentStatusAsync`
  (Confirmed→InFulfillment on first pick; Shipped only when fully dispatched and
  no other open fulfillment order, else PartiallyShipped); **SAL-051 guard** —
  Sales Cancel/CancelLine fail closed once picking has started
  (`IFulfillmentQuery.HasPickingStartedAsync`); fulfillment cancel (FUL-040)
  returns picked goods + releases reservations, unblocking Sales cancel.
- Verify: Fulfillment 20/20, Sales 34/34, Architecture 22/22, test-all 1135.

## INC5 — HTTP surface (`9bdf344`)

`FulfillmentEndpoints` under `/api/v1/fulfillment` (10 routes: create-from-sales-order,
get by id, list by sales order, claim, pick-confirmations, return-picked,
packages, ready-for-dispatch, dispatch, cancel). Thin mapping only; every POST
requires an `Idempotency-Key` header (400 when missing). Error mapping:
branch not-found → 404 (BRN-012), access denied → 403 (BRN-013), service rule
violations → 409 with detail. Policies `perm:fulfillment.read|pick.execute|
dispatch.execute`; Host-side `FulfillmentSeed` grants all three to Company
Administrator only (agent default, TD-11 pattern — owner review).
`HttpAuthMatrixTests`: +10 routes in SEC-13 (34/34 incl. anonymous 401 /
no-permission 403) and INT-052 OpenAPI bearer rows (17/17); the INT-052 lookup
was made segment-aware (route params `{salesOrderId}`/`{lineId}`) without
weakening the assertion. Verify: build 0 errors, format 0, Architecture 22/22,
`test-all.sh` **exit 0 — 1165/1165** (18 projects; one SQL timeout flake in
throwaway-DB creation passed on isolated rerun), leaks 0→0.

---

## Agent defaults (owner review)

1. **Permissions**: all three fulfillment codes → Company Administrator only
   (TD-11 pattern; PRD §2.6.1 states no bundle mapping yet).
2. **HTTP**: `Idempotency-Key` header mandatory on POSTs; error mapping
   404/403/409 per above; create returns 200 with ids (idempotent replay
   semantics), package create 201.
3. **Re-creating** fulfillment for a warehouse that already has an order returns
   the existing order unchanged (incl. Cancelled — cancel first, then Sales flow).
4. **Staging resolution** (FUL-014): first active unblocked Staging location by
   (Code, Id); none → pick fails closed.
5. **Dispatch with no carrier**: allowed (carrier optional, FUL-030 validates
   only when supplied).

## Deferred / skipped (recorded, not implemented)

- **SHP-010 shipment row**: would need a Shipping migration beyond the approved
  budget — deferred to an owner migration decision; handoff is outbox-only.
- **FUL-036…038** invoice-on-dispatch P1B legs: Finance-side; the
  `ShipmentDispatched` consumer (B1) already exists.
- **SAL-061** credit override: blocked on OD-05/ADR-019. **ADR-007** approval
  dependents (FUL-004 hold), **B-12** HTTP matrix dependents, FUL-015 wave,
  FUL-041 workload, label/slip/note print rendering: out of P1 scope.
- **Branch**: `fix/d14-inert-by-default` not merged to main (not approved).

## Verification summary (FULFILL-1)

| Check | Result |
|---|---|
| Build | 0 errors (16 pre-existing NU1903 audit warnings) |
| `dotnet format --verify-no-changes` | exit 0 |
| ArchitectureTests | 22/22 every increment |
| `scripts/test-all.sh` (18 projects) | exit 0 — **1165/1165** at INC5 |
| `AllMigrationsApplyFromScratchTests` | 1/1 (incl. both new migrations) |
| Leaked throwaway DBs | 0→0 every increment |
| Migrations applied to dev DB | none (file-only; throwaway test DBs only) |
