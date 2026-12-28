# CODE-NO-TEST Evidence Audit — December 2026

## Reconciliation update (2026-12-26)

Four rows audited here have since been reclassified in `docs/TRACEABILITY.md` after their test PRs merged into main:
- INV-021 → IMPLEMENTED+TESTED (PR #42 docs reconcile; four INV-021 regression tests present).
- INB-010 → IMPLEMENTED+TESTED (PR #40).
- FUL-035 → IMPLEMENTED+TESTED (PR #41).
- NFR-070 → IMPLEMENTED+TESTED (PR #43).

Eighteen additional rows classified VERIFIED_TESTED below were reclassified to IMPLEMENTED+TESTED in TRACEABILITY on verified test evidence: INV-041, WAC-03, WAC-08, WAC-09, WAC-10, INB-032, INB-034, INB-035, INB-036, INB-038, INB-051, SAL-024, SAL-032, SAL-040, FUL-014, FUL-031, FIN-052, FIN-CALC-15.
- SAL-033 → IMPLEMENTED+TESTED (test added: SAL_033_Confirm_RechecksAvailability_ShortfallBackorders; seed 2m, draft 8m, confirm -> reserve 2m + backorder 6m).
Remaining CODE-NO-TEST rows: PRC-051, PRC-053, FIN-012.


Scope: all 26 requirements currently classified `CODE-NO-TEST` in `docs/TRACEABILITY.md`.
Audit type: evidence audit only. No production code, tests, migrations, or TRACEABILITY counts were changed.

## Summary

- Total audited: 26 (23 now reclassified to IMPLEMENTED+TESTED — 4 above, 18 below, plus SAL-033; 3 remain CODE-NO-TEST)
- VERIFIED_TESTED: 18
- PARTIALLY_TESTED: 4
- IMPLEMENTED_UNTESTED: 3
- BLOCKED: 1
- NOT_IMPLEMENTED: 0

Conclusion: 18 of the 26 `CODE-NO-TEST` rows already have meaningful automated test evidence, usually through non-ID-named tests. Only 3 rows are genuinely implemented without meaningful automated evidence, and 1 row is blocked on an owner decision. No row was found to be completely unimplemented.

## Classification Table

| ID | Priority | Classification | Production Evidence | Test Evidence | Missing Evidence / Next Action |
|---|---|---|---|---|---|
| INV-021 | P1A | PARTIALLY_TESTED | `ReservationService.ReserveAsync`, `ReserveOnceAsync`; idempotency + UPDLOCK/HOLDLOCK comments | `ReservationIntegrationTests.D14_Integration_ConcurrentReserve_NoOverReserve`; `D14_Integration_ConcurrentReserve_MultiLine_NoDeadlock` | No explicit inventory-level test for idempotent double-reserve replay. Add a regression test or accept the existing concurrency evidence. |
| INV-041 | P1A | VERIFIED_TESTED | `AdjustmentOrchestrator`, `TransferOrchestrator`; threshold approval, creator tracking | `AdjustmentOrchestrationTests.INV_041_*` (4); `TransferOrchestrationTests.INV_041_*` (4) | None material. Threshold value itself is hardcoded (Option B). |
| WAC-03 | P1A | VERIFIED_TESTED | `ProductCost` receipt blending; `InboundDbContext` cost precision | `WacCoreTests.WAC_03_*` (3); `ProductCostTests.WAC_03_*` (4) | None material. |
| WAC-08 | P1A | VERIFIED_TESTED | `ProductCost` zero-stock handling | `WacCoreTests.WAC_08_ZeroStock_NextReceiptEstablishesNewWAC`; `ProductCostTests.WAC_08_ZeroStock_NextReceiptEstablishesNewWAC` | None material. |
| WAC-09 | P1A | VERIFIED_TESTED | `InboundDbContext` `HasPrecision(18, 8)`; transfer cost propagation | `WacCoreTests.WAC_09_Scale8_IntermediatesRetained`; `WAC_Scale8_*` (5); `ProductCostTests.WAC_09_Scale8_Rounding_RetainedOnReceipt` | None material. |
| WAC-10 | P1A | VERIFIED_TESTED | `ProductCost` final-issue rounding/dust handling | `WacCoreTests.WAC_10_Rounding_DustOnFinalIssue`; `ProductCostTests.WAC_10_NoResidualDust_OnFinalIssue_TotalRecordedEqualsImplicitValue` | None material. |
| PRC-051 | P1A | PARTIALLY_TESTED | `PurchaseOrderService`, `PurchaseOrderReceiptUpdate`; PO status transitions | `ProcurementDomainTests`: `PRC_050_CreatePurchaseOrder_DraftStatus_ValidLines`, `PRC_055_ReceivePurchaseOrder_PartiallyReceived`, `PRC_054_CancelPurchaseOrder_DraftToCancelled_NoReceipt` | Statuses `Pending Approval`, `Approved`, `Closed`, `Rejected` are not directly tested. Add status-lifecycle tests. |
| PRC-053 | P1A | PARTIALLY_TESTED | `PurchaseOrderService.ReviseExpectedDateAsync`; numbered revision increment after send; re-approval on value increase is explicitly blocked on PRC-003/ADR-007 | `ProcurementDomainTests.PRC_057_*` (5) cover revision increment/history/no-op/cancelled/closed rejection | Re-approval on value increase over threshold remains blocked on ADR-007. Numbered revision itself is implemented and tested. |
| INB-010 | P1A | IMPLEMENTED_UNTESTED | `GoodsReceipt` delivery note/carrier/delivery timestamp fields; `GoodsReceiptService` rejects future delivery timestamp | None found | Add tests for delivery registration fields and future-timestamp rejection. |
| INB-032 | P1A | VERIFIED_TESTED | `InspectionService.StartInspectionSessionAsync` | `GoodsReceiptIntegrationTests.INB_030_Integration_InspectionSession_PartialThenFull_GrCompleted` | No dedicated ID-named test, but partial/full session behavior is covered. |
| INB-034 | P1A | VERIFIED_TESTED | `InspectionService.CompleteInspectionSessionAsync`; `InspectionCompleted` outbox payload | `GoodsReceiptIntegrationTests.INB_030_Integration_InspectionSession_PartialThenFull_GrCompleted` | Payload schema is asserted in part (`isFinal`, `goodsReceiptStatusAfter`); deeper schema assertions optional. |
| INB-035 | P1A | VERIFIED_TESTED | `GoodsReceipt` cumulative accepted/rejected/pending quantities | `GoodsReceiptServiceTests.INB_035_RecordInspection_Valid_UpdatesCumulativeQuantities` | None material. |
| INB-036 | P1A | VERIFIED_TESTED | `InspectionService.RecordInspectionResultAsync` pending-qty guard | `GoodsReceiptServiceTests.INB_036_RecordInspection_ExceedsPendingQty_Rejected`; `INB_036_RecordInspection_NegativeQty_Rejected` | None material. |
| INB-038 | P1A | VERIFIED_TESTED | GR status transitions Under Inspection/Completed | `GoodsReceiptServiceTests.INB_038_CompleteSession_Partial_GrStaysUnderInspection_IsFinalFalse`; `INB_038_CompleteSession_Full_GrBecomesCompleted_IsFinalTrue`; integration partial/full test | None material. |
| INB-051 | P1A | VERIFIED_TESTED | `DiscrepancyService.ResolveDiscrepancyAsync` with required reason and audit | `GoodsReceiptIntegrationTests.INB_051_Integration_ResolveDiscrepancy_WithReason`; `INB_051_Integration_ResolveDiscrepancy_AlreadyResolved_Rejected`; unit tests `INB_051_ResolveDiscrepancy_*` (3) | None material. |
| SAL-024 | P1A | VERIFIED_TESTED | `SalesOrderService.ConfirmAsync` sets `ConfirmedAt` once | `SalesConfirmIntegrationTests.SAL_024_ConfirmedAt_Immutable_SecondConfirmRejected` | None material. |
| SAL-032 | P1A | VERIFIED_TESTED | `SalesOrderService.ConfirmAsync` preconditions: lines, address, active customer | `SalesConfirmIntegrationTests.SAL_032_Confirm_Success_ReservesCreditAndSetsConfirmedAt`; `SAL_032_Confirm_NoAddress_Rejected`; `SAL_032_Confirm_InactiveCustomer_Rejected` | None material. |
| SAL-033 | P1A | PARTIALLY_TESTED | `SalesOrderService.SelectWarehouseAsync` queries availability at confirm; stock reservation handles shortfall | `SalesConfirmIntegrationTests.SAL_044_*` (warehouse selection by availability) | No dedicated test proving availability is re-checked at confirm or that stock becoming unavailable between draft and confirm causes rejection/backorder. |
| SAL-040 | P1A | VERIFIED_TESTED | `SalesAvailabilityQuery` delegates to Inventory availability | `SalesOrderIntegrationTests.SAL_040_Availability_DelegatesToInventoryContract` | None material. |
| FUL-014 | P1A | VERIFIED_TESTED | `ReservationService` picked-reserved tracking; staging excluded from availability | `FulfillmentPickIntegrationTests.FUL_012_*` (staging OnHand/Reserved); `AvailabilityQueryTests.INV_003_Location_StagingAndReceiving_NotAvailable` | No single ID-named FUL-014 test, but combined evidence covers the requirement. |
| FUL-031 | P1A | VERIFIED_TESTED | `FulfillmentService.DispatchAsync` consumes picked-reserved and issues from staging | `FulfillmentPackDispatchIntegrationTests.FUL_031_Dispatch_ConsumesStock_OutboxAndSalesStatusShipped` | None material. |
| FUL-035 | P1A | IMPLEMENTED_UNTESTED | `Dispatch` entity has `Status` only; no invoice financial status field; renderers avoid invoice data | None found | Add schema/serialization or contract test proving dispatch carries dispatch status only. |
| FIN-012 | P1B | BLOCKED | `SupplierPaymentService.RecordPaymentAsync` does not enforce the cap; comment references FIN-012 | None found | Owner decision required: "excess explicitly kept as credit" is ambiguous and a naive cap breaks FIN-010. No Decision Register row exists. |
| FIN-052 | P1B | VERIFIED_TESTED | `SupplierPayment` has `RecordingBranchId`; supplier AP mirrors customer payment pattern | `SupplierPaymentServiceTests.FIN_010_RecordPayment_SetsAllFields`; `SupplierPaymentIntegrationTests.FIN_010_Integration_RecordPayment_SetsAllFields` | No ID-named FIN_052 test, but RecordingBranchId behavior is covered. |
| FIN-CALC-15 | P1B | VERIFIED_TESTED | `SupplierPaymentService.AllocatePaymentAsync` caps allocations | `SupplierPaymentServiceTests.FIN_CALC_16_SupplierPayment_Caps_On_AP_Side` | None material. |
| NFR-070 | P1A | IMPLEMENTED_UNTESTED | No `DateTime.Now`/`DateTimeOffset.Now` in `src`; timestamps use `DateTimeOffset.UtcNow` | None found | Add tests asserting UTC timestamp kind/persistence, or accept the code convention as evidence. |

## Incorrectly Classified Rows

The following rows were classified `CODE-NO-TEST` but have meaningful automated test evidence:

- INV-021 (partial: no-over-commit covered; double-reserve replay not explicitly tested)
- INV-041
- WAC-03
- WAC-08
- WAC-09
- WAC-10
- PRC-051 (partial: subset of statuses)
- PRC-053 (partial: numbered revision covered; re-approval blocked on ADR-007)
- INB-032
- INB-034
- INB-035
- INB-036
- INB-038
- INB-051
- SAL-024
- SAL-032
- SAL-033 (partial: availability queried at confirm, but no dedicated test)
- SAL-040
- FUL-014
- FUL-031
- FIN-052
- FIN-CALC-15

## Genuine Remaining Gaps

1. `INB-010` (P1A): implementation exists, but no automated test for delivery registration fields or future-timestamp rejection.
2. `FUL-035` (P1A): implementation is structural, but no automated test proves dispatch carries dispatch status only.
3. `NFR-070` (P1A): convention appears implemented, but no automated test proves UTC timestamp persistence.
4. `INV-021` (P1A): no-over-commit is tested, but double-reserve/idempotent replay is not explicitly tested.
5. `PRC-051` (P1A): only a subset of PO statuses is tested.
6. `PRC-053` (P1A): numbered revision is tested; re-approval on value increase is blocked on ADR-007.
7. `SAL-033` (P1A): availability is queried at confirm, but there is no dedicated test for re-check/backorder behavior.
8. `FIN-012` (P1B): blocked on an owner decision; implementation does not currently enforce the cap.

## Recommended Next Requirement

Recommended: `INB-010` (P1A).

Reasoning:
- It is P1A and unblocked.
- The implementation already exists, so the gap is concrete missing test evidence rather than a new feature.
- Its acceptance criteria are clear: delivery note reference, carrier/vehicle, and delivery timestamp, with future timestamp rejected.
- It has no dependency on a proposed ADR or an unresolved owner decision.
- It is more self-contained than `SAL-033`, which may require behavior changes and owner clarification.

Alternative if the owner prefers a behavior change rather than test-only work: `SAL-033` (P1A), but it should first be clarified whether confirm must explicitly reject when stock becomes unavailable.

## Files Created

- `docs/CODE-NO-TEST-AUDIT-2026-12.md`

No production code, tests, migrations, or configuration were changed.
TRACEABILITY counts were not changed in this audit cycle.
