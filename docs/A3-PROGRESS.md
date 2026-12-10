# A3 Progress — SupplyForge

Slice: **A3 Sales** (PRD §11). Created: 2026-12-10 (SAL-RESERVE-1).
Authority: PRD (`docs/prd/05-06-sales-SAL.md`) + `docs/D-14-RESERVATION-DECISION-BRIEF.md`
(owner-approved §13 items 1–5) + accepted ADRs. This file tracks increment status only;
it is not a requirements source.
**Active agent:** none · **Last handoff:** 2026-12-10T21:32:00Z (SAL-RESERVE-1 complete;
PART 0 `8fdcb83`, SAL-044 `dcb2bad`, SAL-041/042 `df4085c`, flag flip `5e97c7d`, docs commit
carries this file)

**Files read before planning:** `AGENTS.md` (root), `docs/HANDOFF.md` §2,
`docs/Decision Register.md`, `docs/prd/05-06-sales-SAL.md` (SAL-031/032/040…044/052),
`docs/D-14-RESERVATION-DECISION-BRIEF.md` §3/§3a/§8/§12/§16,
`docs/SALES-CONFIRM-DECISION-BRIEF.md`, `SalesOrderService`, `IReservationCommand` /
`ReservationService`, Sales tests. Library files: none opened this slice — the always-on
rules in `my-ai-knowledge/AGENTS.md` (already loaded) cover this work.

---

## PART 0 — D14-ACCEPT-1 debt check (2026-12-10)

`Inventory.IntegrationTests` detailed logger (`/tmp/test-run-116-part0-inventory.txt`):
**187 passed / 0 failed / 0 skipped**; no `[Fact(Skip)]`/`Skip =` attributes exist in
`tests/Inventory.*`. §12 scenario → test map (brief §12.1–14; 15 pick stays deferred):

| §12 | Scenario | Test(s) |
|---|---|---|
| 1 | Older pending beats newer | `INV_022_Integration_FIFO_OlderPriorityReservedFirst`, `D14_Integration_FIFO_OlderBackorderSatisfiedFirst` |
| 2 | FIFO independent of lock fairness | `INV_022_Integration_FIFO_OlderWinsDespiteLaterArrival` (new), `D14_Integration_ReceiptToOtherWarehouse_NotBlockedByLock` |
| 3 | Two concurrent existing | `D14_Integration_ConcurrentReserve_NoOverReserve` |
| 4 | Absent balance fails closed | `INV_020_Integration_ReserveAbsentBalance_FailsClosed` |
| 5 | Reserve vs receipt race | `D14_Integration_ReceiptVsReserveRace_NoOverReserve` |
| 6 | Adjustment-out / transfer-out / issue refuse reserved | `INV_020_Integration_OutboundRefusesReservedStock`, `INV_020_Integration_TransferOutRefusesReservedStock`, `INV_020_Integration_IssueRefusesReservedStock` |
| 7 | Consume on dispatch | `INV_026_Integration_Consume_ReducesOnHandAndReserved` |
| 8 | Reconciliation invariant + forced drift | `D14_Integration_Reconcile_NoDriftAfterMixedOperations`, `D14_Integration_Reconcile_DetectsForcedDrift`, `D14_Integration_Reconcile_NoDriftAfterBackorderAllocation` |
| 9 | Opposite-order multi-product | `D14_Integration_OppositeOrderMultiProduct_NoDeadlock` (new), `D14_Integration_ConcurrentReceiptsWithBackorder_NoDeadlockFifo` |
| 10 | Partial + backorder | `INV_023_Integration_PartialReservation_CreatesBackorder`, `INV_023_Integration_ReservePartial_BackordersRemainder`, `INV_020_Integration_ReserveFull_NoBackorder` |
| 11 | Duplicate idempotency | `IDEM_Integration_ReserveReplay_ExactlyOneReservation` |
| 12 | Forced 1205 retry | `D14_Integration_ForcedDeadlock1205_RetrySucceedsOnce` |
| 13 | Branch isolation | `BRN_Integration_ReserveForeignBranch_Rejected` |
| 14 | Cancel/reduce release + re-allocate | `D14_Integration_ReallocateAfterRelease_OldestOtherPending`, `INV_025_Integration_Release_FreesReserved` |
| 15 | Pick transition | **Deferred** — Fulfillment (FUL-010) not built; SAL-051 not approved |

Two strict legs were missing and written in PART 0 (commit `8fdcb83`):
`INV_022_Integration_FIFO_OlderWinsDespiteLaterArrival` (§12.2: newer demand arrives/locks
first, older still wins on receipt) and `D14_Integration_OppositeOrderMultiProduct_NoDeadlock`
(§12.9: (A,B) vs (B,A) concurrent multi-line reserves complete). Inventory: 187 → 189.

---

## SAL-RESERVE-1 — SAL-041/042/044 wired, flag ON (2026-12-10)

Owner approvals recorded in Decision Register (2026-12-10): (a) SAL-041/042/044 unblocked;
(b) `Inventory:Reservation:Enabled` → true after green ON verification (OFF supported);
(c) one additive file-only Sales migration if needed for SAL-044 persistence (used).
Not approved: Fulfillment/picking/dispatch, SAL-061 (OD-05/ADR-019), cross-branch
reservation, ADR-007, B-12, package changes, merge to main.

### Implemented

- **SAL-044 selection** (`SalesOrderService.SelectWarehouseAsync`, new
  `IWarehouseQuery.GetWarehousesByBranchAsync` MasterData contract): per line at confirm,
  inside the selling branch; chosen warehouse persisted on `SalesOrderLine.WarehouseId`
  (migration `20261210215332_SalesLineChosenWarehouse`, nullable, file-only — never applied
  to the dev DB; applies in throwaway test DBs).
- **SAL-041 confirm** (`ConfirmAsync`, MOD-12): credit reservation → SAL-044 selection →
  `ConfirmedAt` set (also FIFO `Priority`) → `IReservationCommand.ReserveAsync` per line,
  all in the SAME ambient TXN. Any failure rolls credit, choices and order back together.
  Idempotent replay returns before reserving (Sales claim) — exactly one reservation.
- **SAL-042 short lines**: partial reservation leaves the remainder as Inventory `Backorder`
  (INV-023); the order still confirms. **Cancel-line** (`CancelLineAsync`, SAL-050): per-line
  stock release (new `IReservationCommand.ReleaseLineAsync`, INV-025) + partial credit
  release (MOD-14) + line removal, atomically; freed capacity re-allocates FIFO (§3a).
- **SAL-052 cancel**: stock `ReleaseAsync` added beside the credit release in `CancelAsync`;
  allocator re-allocates to the oldest pending backorder.
- **Flag OFF** (WORK 4, agent default): Confirm/Cancel/CancelLine **fail closed** with a
  clear SAL-041/042/052 domain error — never crash opaquely, never silently skip. Detection
  via new `IReservationCommand.IsEnabled` (real impl true; `DisabledReservationCommand` false).
- **Finance MOD-12 race fix** (`CreditExposureService.ReserveAsync`): concurrent
  first-reservations for one customer both took the create branch and the loser died on
  `IX_CustomerCreditExposure_CustomerId` (2627). The ambient TXN survives a statement abort,
  so the loser now detaches its inserts (`ChangeTracker.Clear`) and retries once against the
  committed row; audit write moved after the guarded save so a retry cannot duplicate it.
  Exposed by `SAL_041_ConcurrentConfirms_NeverOverReserve`; Finance suite still 79/79.
- **Idempotency keys**: Sales passes its caller key through unmodified to Inventory
  (its service scopes claims by command/order/line/user) — embedding GUIDs again overflowed
  the 200-char `platform.IdempotencyKey.Key` column (found by `SAL_042_CancelLine_*`).

### Agent defaults (owner review)

1. **SAL-044**: customer-default leg unavailable — `Customer` has no default-warehouse field
   and the order has no document warehouse. Deterministic in-branch rule instead: greatest
   `Available` among the selling branch's **active** warehouses; ties keep (Code, Id) order;
   all-zero → first active warehouse (shortfall backorders there); no active warehouse →
   confirm domain error with full rollback.
2. **Flag OFF**: fail-closed domain error on Confirm/Cancel/CancelLine (above).
3. **Cancel-line**: last remaining line cannot be cancelled individually (cancel the order);
   full-line release only. **Quantity reduction** of a retained line is deferred — no such
   endpoint exists (SAL-050 Draft edits precede any reservation); partial-release contract
   is a follow-up. **Ship-partial** left unimplemented — it needs Fulfillment (SAL-051).
4. No HTTP endpoint added for cancel-line (service-level only; follows the existing Sales
   command patterns when an endpoint slice is scheduled).

### Tests (+15 Sales, all real SQL, requirement IDs in names)

`SAL_044_Confirm_SelectsWarehouseWithBestAvailability`, `..._TieBreaksByWarehouseCodeOrder`,
`..._AllZeroAvailability_FirstActiveWarehouse`, `..._InactiveWarehouseExcluded`,
`..._NoWarehouseInSellingBranch_RejectedAndRolledBack`;
`SAL_041_Confirm_ReservesStockPerLine`, `SAL_041_Confirm_CreditDecline_RollsBackWithNoReservation`,
`SAL_041_Confirm_ReservationFailure_RollsBackCreditAtomically`,
`SAL_041_Confirm_IdempotentReplay_OneReservation`, `SAL_041_ConcurrentConfirms_NeverOverReserve`;
`SAL_042_PartialReservation_BackordersRemainder_StillConfirms`,
`SAL_042_CancelLine_ReleasesLineReservationAndCredit`;
`SAL_052_INV_025_Cancel_ReleasesAndReallocatesToOldestBackorder`;
`SEC_12_Confirm_ForeignBranch_DeniedWithNoReservation`;
`SAL_041_Confirm_ReservationDisabled_FailsClosed`.
Existing `SalesConfirmIntegrationTests` fixture upgraded to full composition (Inventory DB
enlisted in the ambient session, ON-mode reservation, seeded warehouse).

### Verification — OFF vs ON (2026-12-10, logs in `/tmp/test-run-116…141-*.txt`)

| Check | Flag OFF (pre-flip) | Flag ON (post-flip) |
|---|---|---|
| Build | 0 errors (2 NU1903 restore audit warnings on Sales.IntegrationTests only) | same code, included in test-all builds |
| `dotnet format --verify-no-changes` | exit 0 | unchanged tree (appsettings only) |
| ArchitectureTests | 22/22 | 22/22 (in test-all) |
| Sales Unit + Integration | 12/12 + 34/34 | 12/12 + **34/34 ×3** |
| Inventory Unit + Integration | 49/49 + 189/189 | 49/49 + **189/189 ×3** |
| Finance Unit + Integration | 173/173 + 79/79 | 173/173 + 79/79 (in test-all) |
| `AllMigrationsApplyFromScratchTests` | 1/1 | 1/1 |
| `scripts/test-all.sh` (17 projects) | **exit 0 — 1109/1109** | **exit 0 — 1109/1109** |
| Leaked throwaway DBs (dry-run) | 0 → 0 | 0 → 0 |

### Deferred / next

Fulfillment module (SAL-051 ship-partial, INV-024 pick, A4 dispatch) is the next slice.
SAL-061 credit override stays blocked on OD-05/ADR-019; ADR-007 and B-12 remain owner
decisions. Quantity-reduction endpoint + partial-release contract deferred (above).
