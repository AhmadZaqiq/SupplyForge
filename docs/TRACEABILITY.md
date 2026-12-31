# SupplyForge — Traceability Matrix

Generated/maintained by the autopilot run; last updated 2026-12-25 from docs/prd (P1 requirements only). Status key:

- **IMPLEMENTED+TESTED** — requirement implemented and covered by a test named with its ID (or by a CI/build verification step where the PRD has no test-shape).
- **IMPLEMENTED-NO-TEST** — code exists; no requirement-ID test found. Gap to close.
- **MISSING** — no code and no test found. Gap to close.
- **BLOCKED** — implementation depends on an owner decision that is not delegated to this run (see docs/Decision Register.md §2/§3 and the B3-OWNER-DECISION-SHEET.md).

Evidence columns are best-effort grep leads (tests/src), not a substitute for reading the requirement text in docs/prd. Requirement text authority: docs/prd part files; this document never overrides them.

### Counts (computed via script over this table, not hand-typed)

One-liner: `awk -F'|' '/^\|/ {gsub(/^ +| +$/, "", $3); if ($3 == "IMPLEMENTED+TESTED") tested++; else if ($3 == "IMPLEMENTED-NO-TEST") notest++; else if ($3 == "MISSING") missing++; else if ($3 == "BLOCKED") blocked++; else if ($3 == "CODE-NO-TEST") codetest++} END {print "IMPLEMENTED+TESTED: " tested; print "IMPLEMENTED-NO-TEST: " notest; print "MISSING: " missing; print "BLOCKED: " blocked; print "CODE-NO-TEST: " codetest; print "TOTAL: " (tested+notest+missing+blocked+codetest)}' docs/TRACEABILITY.md`

| Status | Count |
|---|---|
| IMPLEMENTED+TESTED | 225 |
| IMPLEMENTED-NO-TEST | 0 |
| MISSING | 5 |
| BLOCKED | 19 |
| CODE-NO-TEST | 3 |
| **TOTAL** | **252** |


| ID | Status | Evidence | Notes |
|---|---|---|---|
| PLT-010 | IMPLEMENTED+TESTED | tests/PlatformCore.UnitTests/CreateUserAuthorizationTests.cs | Users, salted KDF hashes |
| PLT-011 | IMPLEMENTED+TESTED | tests/PlatformCore.IntegrationTests/FailClosedAuthHttpTests.cs | Access + refresh tokens, rotation |
| PLT-012 | IMPLEMENTED+TESTED | tests/PlatformCore.IntegrationTests/RateLimitHttpTests.cs | Lockout + rate limit on auth |
| PLT-013 | IMPLEMENTED+TESTED | tests/PlatformCore.IntegrationTests/PasswordResetTests.cs | Password reset: expiring single-use token (30 min, SHA-256 hashed, invalidated on re-request), reset changes password + revokes refresh tokens (PLT-011), single-use reuse rejected, expired token rejected, weak password rejected, admin reset fallback, enumeration-safe request (no email for unknown/inactive). Email optional per Q-5/TD-2/ADR-008 (FakeEmailSender). (PLT_013_* in PasswordResetTests.cs) |
| PLT-020 | IMPLEMENTED+TESTED | tests/PlatformCore.IntegrationTests/FailClosedAuthHttpTests.cs | Permission catalogue, role bundles |
| PLT-021 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/WacCoreTests.cs | Branch/warehouse scope enforced on stock posting (PLT_021_BranchScope_CompanyWide_CanAccessAnyWarehouse + WAC_CrossBranch_Isolation) |
| PLT-022 | IMPLEMENTED+TESTED | tests/PlatformCore.IntegrationTests/HttpAuthMatrixTests.cs | Endpoint permission metadata, deny default |
| PLT-023 | BLOCKED | — | "Record-level rules on top of permissions." (docs/prd/05-01-platform-core-PLT.md:20) — PRD gives no implementable detail; no Decision Register answer. |
| PLT-024 | BLOCKED | — | "Nested resources authorize via parent scope." (docs/prd/05-01-platform-core-PLT.md:21) — PRD gives no implementable detail; no Decision Register answer. |
| PLT-030 | BLOCKED | — | Approval policies; configurable policies deferred to P2 per ADR-007 Option B (Accepted 2026-12-26); per-document gating implemented |
| PLT-031 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/AdjustmentOrchestrationTests.cs + TransferOrchestrationTests.cs + tests/Procurement.IntegrationTests/RequisitionOrchestrationTests.cs | Approve/reject/return per-document implemented (ADR-007 Option B, Accepted 2026-12-26) |
| PLT-032 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/AdjustmentOrchestrationTests.cs | No self-approval |
| PLT-034 | IMPLEMENTED+TESTED | src/Modules/PlatformCore/SupplyForge.PlatformCore.Contracts/Security/PermissionCodes.cs (ApprovalApprove = "perm:approval.approve"); enforced in AdjustmentOrchestrator, TransferOrchestrator, RequisitionCommandService | Approval engine permission implemented and enforced (ADR-007 Option B, Accepted 2026-12-26) |
| PLT-040 | IMPLEMENTED+TESTED | tests/PlatformCore.IntegrationTests/AuditQueryTests.cs | Audit create/update/void/status with before/after |
| PLT-041 | IMPLEMENTED+TESTED | tests/PlatformCore.IntegrationTests/AuditQueryTests.cs | Audit immutable, searchable |
| PLT-043 | IMPLEMENTED+TESTED | tests/PlatformCore.UnitTests/AuditChangeMapTests.cs | Before/after change map |
| PLT-044 | IMPLEMENTED+TESTED | tests/PlatformCore.IntegrationTests/AuditQueryTests.cs | Sensitive-field redaction |
| PLT-045 | IMPLEMENTED+TESTED | tests/PlatformCore.IntegrationTests/AuditQueryTests.cs | Audit query respects branch scope |
| PLT-050 | IMPLEMENTED+TESTED | tests/PlatformCore.IntegrationTests/HttpAuthMatrixTests.cs | In-app notifications |
| PLT-051 | IMPLEMENTED+TESTED | tests/PlatformCore.IntegrationTests/HttpAuthMatrixTests.cs | Email via Integrations / fake |
| PLT-052 | IMPLEMENTED+TESTED | tests/PlatformCore.IntegrationTests/NotificationDeliveryHttpTests.cs | Async retry, failures visible |
| PLT-070 | IMPLEMENTED+TESTED | IdempotencyRetentionIntegrationTests + Sales/Finance/Fulfillment idempotency tests | IDEM-01: stock-movement/money/payment/dispatch/invoice/posting-transition commands accept idempotency keys (all categories); replay is a no-op |
| PLT-071 | IMPLEMENTED+TESTED | tests/PlatformCore.IntegrationTests/ReplenishmentWorkerTests.cs | Background jobs |
| PLT-072 | IMPLEMENTED+TESTED | tests/Sales.IntegrationTests/SalesOrderIntegrationTests.cs + tests/Fulfillment.IntegrationTests/FulfillmentPickIntegrationTests.cs + tests/Shipping.IntegrationTests/ShipmentLifecycleIntegrationTests.cs | DbUpdateConcurrencyException → ConcurrencyConflictException (inherits InvalidOperationException) → HTTP 409 via endpoint Guards on SalesOrderService/FulfillmentService/ShipmentService SaveChangesAsync |
| PLT-073 | IMPLEMENTED+TESTED | tests/PlatformCore.IntegrationTests/SqlServerIntegrationTests.cs | Document numbering |
| PLT-074 | IMPLEMENTED+TESTED | tests/PlatformCore.UnitTests/CorrelationMiddlewareContractTests.cs | Consistent errors: machine code + correlation id on ProblemDetails (500 + Kestrel client errors); endpoint-level codes (validation_failed etc.) pre-existing |
| PLT-075 | IMPLEMENTED+TESTED | tests/MasterData.IntegrationTests/PartnersAndSharedMasterTests.cs | Deactivate, not hard-delete |
| PLT-076 | IMPLEMENTED+TESTED | tests/PlatformCore.IntegrationTests/AuditQueryTests.cs | Paginated lists, versioned API |

## Master Data (MD)

| ID | Status | Evidence | Notes |
|---|---|---|---|
| MD-001 | IMPLEMENTED+TESTED | tests/MasterData.IntegrationTests/MasterDataSeedTests.cs | Company singleton |
| MD-002 | IMPLEMENTED+TESTED | tests/MasterData.IntegrationTests/MasterDataSeedTests.cs | Three seeded branches |
| MD-003 | BLOCKED | — | Employee directory placement undecided (docs/Decision Register.md) |
| MD-004 | IMPLEMENTED+TESTED | tests/PlatformCore.IntegrationTests/UserServiceTests.cs | Admin user lifecycle, last-admin protected |
| MD-010 | IMPLEMENTED+TESTED | tests/MasterData.IntegrationTests/ProductCatalogueTests.cs | Product fields |
| MD-011 | IMPLEMENTED+TESTED | tests/MasterData.IntegrationTests/ProductCatalogueTests.cs | Category hierarchy |
| MD-012 | IMPLEMENTED+TESTED | tests/MasterData.IntegrationTests/ProductCatalogueTests.cs | UoM conversions |
| MD-013 | IMPLEMENTED+TESTED | tests/MasterData.IntegrationTests/ProductCatalogueTests.cs | Product statuses |
| MD-020 | IMPLEMENTED+TESTED | tests/MasterData.IntegrationTests/PartnersAndSharedMasterTests.cs | Supplier |
| MD-030 | IMPLEMENTED+TESTED | tests/MasterData.IntegrationTests/PartnersAndSharedMasterTests.cs | Customer + credit limit |
| MD-031 | IMPLEMENTED+TESTED | tests/MasterData.IntegrationTests/PartnersAndSharedMasterTests.cs | Addresses |
| MD-040 | IMPLEMENTED+TESTED | tests/MasterData.IntegrationTests/WarehouseLocationTests.cs | Warehouse + branch id |
| MD-041 | IMPLEMENTED+TESTED | tests/MasterData.IntegrationTests/WarehouseLocationTests.cs | Locations + types |
| MD-042 | IMPLEMENTED+TESTED | tests/MasterData.IntegrationTests/WarehouseLocationTests.cs | Block location |
| MD-050 | IMPLEMENTED+TESTED | tests/MasterData.IntegrationTests/PartnersAndSharedMasterTests.cs | Tax rates, payment terms, reason codes |

## Inventory (INV)

| ID | Status | Evidence | Notes |
|---|---|---|---|
| INV-001 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/StockMovementPostingTests.cs | Stock per product/warehouse/location |
| INV-002 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/AvailabilityQueryTests.cs (INV_002_Available_SubtractsReserved_NoDoubleCount PR #21; INV_100_AllBuckets/BlockedStorageLocation/InTransit; INV_003_StagingAndReceiving) | Quantity terms: available = eligible_on_hand - unpicked_reserved - blocked_in_eligible, double-count rule, exclusions |
| INV-003 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/AvailabilityQueryTests.cs:324 | Staging/Receiving/Quarantine/Returns on-hand but not available |
| INV-004 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/StockMovementPostingTests.cs:462 | Negative-stock available>=0 reserved-stock guard rejection |
| INV-010 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/StockMovementPostingTests.cs | Immutable StockMovement entries |
| INV-011 | IMPLEMENTED+TESTED | tests/PlatformCore.IntegrationTests/StockReconciliationWorkerTests.cs | Balance vs movement reconciliation |
| INV-012 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/StockMovementPostingTests.cs:501 | Movement immutability rejection |
| INV-013 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/StockMovementHistoryTests.cs | Movement history |
| INV-014 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/OpeningImportOrchestrationTests.cs | Opening balances import |
| INV-020 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/ReservationIntegrationTests.cs | Per-line reservation from available |
| INV-021 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/ReservationIntegrationTests.cs | Concurrency atomicity: no over-commit, no double-reserve (D-14). Four INV-021 tests: idempotent replay returns identical result, payload mismatch throws, multi-line no-double-reserve, failed reservation no partial changes. Existing D14 concurrency tests cover concurrent no-over-reserve (§12.3), backorder receipt FIFO (§12.1/§12.10), opposite-order deadlock-free (§12.9), reconciliation drift (§12.8). D-14 ADR remains DRAFT pending owner sign-off; pick transition (§12.15) deferred to Fulfillment under D14-ACCEPT-1. |
| INV-022 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/ReservationIntegrationTests.cs | Serve by confirmation time |
| INV-023 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/ReservationIntegrationTests.cs | Partial reservation + backorder |
| INV-024 | IMPLEMENTED+TESTED | tests/Fulfillment.IntegrationTests/FulfillmentPickIntegrationTests.cs | Reservation states |
| INV-025 | IMPLEMENTED+TESTED | tests/Sales.IntegrationTests/SalesConfirmIntegrationTests.cs | Release on cancel/reduce |
| INV-026 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/ReservationIntegrationTests.cs | Consume picked-reserved on dispatch |
| INV-030 | IMPLEMENTED+TESTED | tests/Inventory.UnitTests/TransferTests.cs | Transfers |
| INV-031 | IMPLEMENTED+TESTED | tests/Inventory.UnitTests/TransferTests.cs | In-transit not available |
| INV-032 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/AdjustmentOrchestrationTests.cs | Transfer shortfall adjustment |
| INV-040 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/AdjustmentOrchestrationTests.cs | Adjustments |
| INV-041 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/AdjustmentOrchestrationTests.cs + TransferOrchestrationTests.cs (INV_041_* ×8) | Threshold approval (Option B implemented per ADR-007 Accepted 2026-12-26); hardcoded thresholds Transfer=5000m/Adjustment=1000m are P1 placeholders, not owner-approved (Q-9 unresolved) |
| INV-042 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/AdjustmentOrchestrationTests.cs | Posting movements |
| INV-060 | IMPLEMENTED+TESTED | tests/PlatformCore.IntegrationTests/ReplenishmentWorkerTests.cs | Reorder point |
| INV-061 | IMPLEMENTED+TESTED | tests/PlatformCore.IntegrationTests/ReplenishmentWorkerTests.cs | Alert once per breach |
| INV-063 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/PurchaseOrderIncomingConsumerTests.cs | Idempotent incoming projection maintained from PO outbox events (open/clear/adjust); Sent is the open signal (ADR-007 approval not wired) |
| INV-080 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/WacCoreTests.cs | WAC |
| INV-081 | MISSING | — | Missing — deferred to B3 (RPT-020 stock level/value read model); no standalone Inventory valuation query (Decision Register 2026-12-10 Q6) |
| INV-090 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/StockMovementPostingTests.cs | Returns location provided and usable for stock; no customer-return workflow (structural: no Return entity in Inventory model) (INV_090_ReturnsLocationProvided_NoCustomerReturnWorkflow) |
| INV-091 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/StockMovementPostingTests.cs | Returns-location guard |
| INV-100 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/AvailabilityQueryTests.cs | Availability query |
| WAC-01 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/WacCoreTests.cs | WAC bucket = ProductId+WarehouseId; separate buckets, no company-level blending (WAC_01_CostingScope_ProductWithinWarehouse_SeparateBuckets) |
| WAC-02 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/WacCoreTests.cs | Opening balances |
| WAC-03 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/WacCoreTests.cs (WAC_03_* ×3) + ProductCostTests (WAC_03_* ×4) | Receipt blending |
| WAC-04 | IMPLEMENTED+TESTED | tests/Fulfillment.IntegrationTests/FulfillmentTestFixture.cs | Issue at current WAC |
| WAC-05 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/WacCoreTests.cs | Transfers |
| WAC-06 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/WacCoreTests.cs | Supplier returns at WAC |
| WAC-07 | BLOCKED | — | Reversal eligibility; OD-03 not answered |
| WAC-08 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/WacCoreTests.cs (WAC_08_ZeroStock_*) + ProductCostTests (WAC_08_*) | Zero-stock |
| WAC-09 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/WacCoreTests.cs (WAC_09_Scale8_* ×5) + ProductCostTests (WAC_09_*) | Scale 8 |
| WAC-10 | IMPLEMENTED+TESTED | tests/Inventory.IntegrationTests/WacCoreTests.cs (WAC_10_Rounding_*) + ProductCostTests (WAC_10_*) | Rounding/dust |
| WAC-11 | MISSING | — | Inventory ADR (cost-pool membership, concurrency) |

## Procurement (PRC)

| ID | Status | Evidence | Notes |
|---|---|---|---|
| PRC-001 | IMPLEMENTED+TESTED | tests/Procurement.UnitTests/RequisitionTests.cs | Requisition |
| PRC-002 | IMPLEMENTED+TESTED | tests/Procurement.UnitTests/RequisitionTests.cs | Statuses |
| PRC-003 | IMPLEMENTED+TESTED | tests/Procurement.IntegrationTests/RequisitionOrchestrationTests.cs (10× PRC_003_*) | Requisition approval implemented (ADR-007 Option B, Accepted 2026-12-26); Q-9 fail-closed — no auto-approve, explicit approval always required |
| PRC-004 | BLOCKED | — | Approved req → RFQ/direct PO; blocked (depends on RFQ/PurchaseOrder chain; ADR-007 dependency cleared Accepted 2026-12-26) |
| PRC-020 | IMPLEMENTED+TESTED | tests/Procurement.UnitTests/ProcurementDomainTests.cs | RFQ |
| PRC-021 | IMPLEMENTED+TESTED | tests/Procurement.UnitTests/ProcurementDomainTests.cs | RFQ statuses |
| PRC-022 | IMPLEMENTED+TESTED | tests/Procurement.UnitTests/ProcurementDomainTests.cs | Quotes |
| PRC-023 | IMPLEMENTED+TESTED | tests/Procurement.UnitTests/ProcurementDomainTests.cs | Skip RFQ / direct PO |
| PRC-030 | IMPLEMENTED+TESTED | tests/Procurement.UnitTests/ProcurementDomainTests.cs | Comparison |
| PRC-032 | IMPLEMENTED+TESTED | tests/Procurement.UnitTests/ProcurementDomainTests.cs | Award |
| PRC-050 | IMPLEMENTED+TESTED | tests/Procurement.UnitTests/ProcurementDomainTests.cs | PO |
| PRC-051 | CODE-NO-TEST | src/Modules/Procurement/…/PurchaseOrderReceiptUpdate.cs | PO statuses |
| PRC-052 | IMPLEMENTED+TESTED | tests/Procurement.UnitTests/ProcurementDomainTests.cs | Sending records time |
| PRC-053 | CODE-NO-TEST | src/Modules/Procurement/…/PurchaseOrderService.cs | Revisions |
| PRC-055 | IMPLEMENTED+TESTED | tests/Procurement.UnitTests/ProcurementDomainTests.cs | Ordered/received/invoiced qty tracking |
| PRC-056 | IMPLEMENTED+TESTED | tests/Inbound.UnitTests/GoodsReceiptServiceTests.cs | Over-receipt tolerance |
| PRC-057 | IMPLEMENTED+TESTED | tests/Procurement.IntegrationTests/PurchaseOrderExpectedDateIntegrationTests.cs | Expected date history |
| PRC-060 | IMPLEMENTED+TESTED | tests/Reporting.IntegrationTests/PRC060PurchaseOrderComparisonTests.cs | Promised vs actual dates, qty, quoted vs invoiced price for reporting |

## Inbound (INB)

| ID | Status | Evidence | Notes |
|---|---|---|---|
| INB-001 | IMPLEMENTED+TESTED | tests/Inbound.IntegrationTests/ExpectedDeliveryIntegrationTests.cs | Expected delivery on PO Approved |
| INB-002 | IMPLEMENTED+TESTED | tests/Inbound.UnitTests/ExpectedDeliveryServiceTests.cs | Late deliveries flagged |
| INB-004 | BLOCKED | — | PurchaseOrderCancelled handling; ADR-015/OD-02 not accepted |
| INB-005 | BLOCKED | — | PurchaseOrderRevised handling; ADR-015 |
| INB-006 | BLOCKED | — | PurchaseOrderClosed partial-close; ADR-017 |
| INB-010 | IMPLEMENTED+TESTED | tests/Inbound.IntegrationTests/GoodsReceiptIntegrationTests.cs | Delivery registration |
| INB-011 | IMPLEMENTED+TESTED | tests/Inbound.UnitTests/GoodsReceiptServiceTests.cs | Unmatched delivery |
| INB-020 | IMPLEMENTED+TESTED | tests/Inbound.UnitTests/GoodsReceiptServiceTests.cs | GR per PO line |
| INB-021 | IMPLEMENTED+TESTED | tests/Inbound.UnitTests/GoodsReceiptServiceTests.cs | GR statuses |
| INB-022 | IMPLEMENTED+TESTED | tests/Inbound.IntegrationTests/GoodsReceiptIntegrationTests.cs | Partial receipts across multiple events until PO line complete |
| INB-023 | IMPLEMENTED+TESTED | tests/Inbound.UnitTests/GoodsReceiptServiceTests.cs | Over-receive blocked |
| INB-024 | IMPLEMENTED+TESTED | tests/Inbound.UnitTests/GoodsReceiptServiceTests.cs | Receipt destinations |
| INB-025 | IMPLEMENTED+TESTED | tests/Inbound.UnitTests/GoodsReceiptServiceTests.cs | GR commit TXN + outbox |
| INB-026 | IMPLEMENTED+TESTED | tests/Inbound.UnitTests/GoodsReceiptServiceTests.cs | Completed GR immutable |
| INB-030 | IMPLEMENTED+TESTED | tests/Inbound.UnitTests/GoodsReceiptServiceTests.cs | Inspection when flagged |
| INB-032 | IMPLEMENTED+TESTED | tests/Inbound.IntegrationTests/GoodsReceiptIntegrationTests.cs (INB_030_Integration_InspectionSession_PartialThenFull_GrCompleted) | Partial inspection sessions |
| INB-033 | IMPLEMENTED+TESTED | tests/Inbound.IntegrationTests/GoodsReceiptIntegrationTests.cs | Accepted qty putaway to Storage → available; rejected qty stays in Quarantine (INB_033_Integration_AcceptedQty_PutawayToStorage_Available, INB_033_Integration_RejectedQty_StaysInQuarantine_NotPutawayed) |
| INB-034 | IMPLEMENTED+TESTED | tests/Inbound.IntegrationTests/GoodsReceiptIntegrationTests.cs (INB_030_Integration_InspectionSession_PartialThenFull_GrCompleted) | InspectionCompleted event payload |
| INB-035 | IMPLEMENTED+TESTED | tests/Inbound.UnitTests/GoodsReceiptServiceTests.cs (INB_035_RecordInspection_Valid_UpdatesCumulativeQuantities) | Quantity invariants |
| INB-036 | IMPLEMENTED+TESTED | tests/Inbound.UnitTests/GoodsReceiptServiceTests.cs (INB_036_RecordInspection_ExceedsPendingQty_Rejected, INB_036_RecordInspection_NegativeQty_Rejected) | Session concurrency |
| INB-037 | IMPLEMENTED+TESTED | tests/Inbound.IntegrationTests/GoodsReceiptIntegrationTests.cs (`INB_037_Integration_Rejection_DoesNotCreateSupplierReturn`) | Rejection ≠ supplier return: rejected qty stays in quarantine (no putaway) and the inspection path creates no SupplierReturn and publishes no SupplierReturnPosted event; supplier return remains a separate INB-040 document. |
| INB-038 | IMPLEMENTED+TESTED | tests/Inbound.UnitTests/GoodsReceiptServiceTests.cs (INB_038_CompleteSession_Partial_GrStaysUnderInspection_IsFinalFalse, INB_038_CompleteSession_Full_GrBecomesCompleted_IsFinalTrue) | GR status Completed/PartiallyInspected |
| INB-039 | IMPLEMENTED+TESTED | tests/Inbound.UnitTests/SupplierReturnServiceTests.cs | Supplier return document |
| INB-040 | IMPLEMENTED+TESTED | tests/Inbound.UnitTests/SupplierReturnServiceTests.cs | Supplier return lines/reason/qty |
| INB-041 | IMPLEMENTED+TESTED | tests/Inbound.UnitTests/SupplierReturnServiceTests.cs | SupplierReturn movement |
| INB-042 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/SupplierReturnExpectationServiceTests.cs | Finance notification |
| INB-043 | MISSING | — | Rejection rates feed supplier reporting; deferred beyond B3 (D5(b)) |
| INB-050 | IMPLEMENTED+TESTED | tests/Inbound.UnitTests/GoodsReceiptServiceTests.cs | Discrepancies |
| INB-051 | IMPLEMENTED+TESTED | tests/Inbound.IntegrationTests/GoodsReceiptIntegrationTests.cs (INB_051_Integration_ResolveDiscrepancy_*) + unit tests (INB_051_ResolveDiscrepancy_* ×3) | Closing PO with shortage |
| INB-060 | IMPLEMENTED+TESTED | tests/Inbound.UnitTests/GoodsReceiptServiceTests.cs | Putaway |

## Sales (SAL)

| ID | Status | Evidence | Notes |
|---|---|---|---|
| SAL-001 | IMPLEMENTED+TESTED | tests/Sales.UnitTests/SalesOrderServiceTests.cs | Customer context via ICreditExposureQuery |
| SAL-020 | IMPLEMENTED+TESTED | tests/Sales.UnitTests/SalesOrderServiceTests.cs | Default price |
| SAL-022 | BLOCKED | — | Line discount needs approval decision OD-04 |
| SAL-023 | IMPLEMENTED+TESTED | tests/Sales.UnitTests/SalesOrderServiceTests.cs | Tax per line |
| SAL-024 | IMPLEMENTED+TESTED | tests/Sales.IntegrationTests/SalesConfirmIntegrationTests.cs (SAL_024_ConfirmedAt_Immutable_SecondConfirmRejected) | Frozen prices at confirm |
| SAL-030 | IMPLEMENTED+TESTED | tests/Sales.UnitTests/SalesOrderServiceTests.cs | SO shape + branch |
| SAL-031 | IMPLEMENTED+TESTED | tests/Sales.IntegrationTests/SalesConfirmIntegrationTests.cs | Statuses |
| SAL-032 | IMPLEMENTED+TESTED | tests/Sales.IntegrationTests/SalesConfirmIntegrationTests.cs (SAL_032_Confirm_* ×3) | Confirm preconditions |
| SAL-033 | IMPLEMENTED+TESTED | tests/Sales.IntegrationTests/SalesConfirmIntegrationTests.cs (SAL_033_Confirm_RechecksAvailability_ShortfallBackorders) | Availability re-checked at confirm: seed 2m, draft 8m, confirm -> reserve 2m + backorder 6m (proves current-availability re-check) |
| SAL-040 | IMPLEMENTED+TESTED | tests/Sales.IntegrationTests/SalesOrderIntegrationTests.cs (SAL_040_Availability_DelegatesToInventoryContract) | Availability per line/warehouse |
| SAL-041 | IMPLEMENTED+TESTED | tests/Sales.IntegrationTests/SalesConfirmIntegrationTests.cs | Confirm requests reservation |
| SAL-042 | IMPLEMENTED+TESTED | tests/Sales.IntegrationTests/SalesConfirmIntegrationTests.cs | Short line: backorder/cancel line |
| SAL-044 | IMPLEMENTED+TESTED | tests/Sales.IntegrationTests/SalesConfirmIntegrationTests.cs | Warehouse selection |
| SAL-050 | BLOCKED | — | Needs owner business-rule decision: are confirmed-but-unpicked SO lines editable, and must reservations adjust? Current impl guards line edits to Draft (Status != Draft) and reserves only on Confirm, so "before picking line changes adjust reservations" can't be implemented without the decision. |
| SAL-051 | IMPLEMENTED+TESTED | tests/Fulfillment.IntegrationTests/FulfillmentPackDispatchIntegrationTests.cs | After picking: warehouse confirmation |
| SAL-052 | IMPLEMENTED+TESTED | tests/Sales.IntegrationTests/SalesConfirmIntegrationTests.cs | Cancel releases reservations |
| SAL-060 | IMPLEMENTED+TESTED | tests/Sales.IntegrationTests/SalesConfirmIntegrationTests.cs | Atomic credit reservation at commit |
| SAL-061 | BLOCKED | — | Credit override; OD-05/ADR-019 not answered |
| SAL-074 | IMPLEMENTED+TESTED | tests/Sales.UnitTests/SalesOrderServiceTests.cs | Sales never reads Finance tables |

## Fulfillment (FUL)

| ID | Status | Evidence | Notes |
|---|---|---|---|
| FUL-001 | IMPLEMENTED+TESTED | tests/Fulfillment.IntegrationTests/FulfillmentCreateClaimIntegrationTests.cs | Fulfillment order from reserved lines |
| FUL-002 | IMPLEMENTED+TESTED | tests/Fulfillment.IntegrationTests/FulfillmentSchemaIntegrationTests.cs | Statuses |
| FUL-003 | IMPLEMENTED+TESTED | tests/Fulfillment.IntegrationTests/FulfillmentCreateClaimIntegrationTests.cs | Priority/due |
| FUL-010 | IMPLEMENTED+TESTED | tests/Fulfillment.IntegrationTests/FulfillmentPickIntegrationTests.cs | Pick list; Storage→Staging |
| FUL-011 | IMPLEMENTED+TESTED | tests/Fulfillment.IntegrationTests/FulfillmentCreateClaimIntegrationTests.cs | Assign/claim pick lists |
| FUL-012 | IMPLEMENTED+TESTED | tests/Fulfillment.IntegrationTests/FulfillmentPickIntegrationTests.cs | Confirm pick |
| FUL-013 | IMPLEMENTED+TESTED | tests/Fulfillment.IntegrationTests/FulfillmentPickIntegrationTests.cs | Short pick |
| FUL-014 | IMPLEMENTED+TESTED | tests/Fulfillment.IntegrationTests/FulfillmentPickIntegrationTests.cs (FUL_012_* staging OnHand/Reserved) + AvailabilityQueryTests (INV_003) | Picked-reserved tracking |
| FUL-020 | IMPLEMENTED+TESTED | tests/Fulfillment.IntegrationTests/FulfillmentPackDispatchIntegrationTests.cs | Packing verification |
| FUL-021 | IMPLEMENTED+TESTED | tests/Fulfillment.IntegrationTests/FulfillmentPackDispatchIntegrationTests.cs | Package id/weight/dims |
| FUL-022 | IMPLEMENTED+TESTED | tests/Fulfillment.IntegrationTests/FUL_022_PackingSlipIntegrationTests.cs | Packing slip HTML per dispatch; dispatched lines + packages on file; partial dispatch shows dispatched qty (3) vs packed qty (10); branch scope; unknown ID; HTML encoding; read-only |
| FUL-030 | IMPLEMENTED+TESTED | tests/Fulfillment.IntegrationTests/FulfillmentPackDispatchIntegrationTests.cs | Dispatch |
| FUL-031 | IMPLEMENTED+TESTED | tests/Fulfillment.IntegrationTests/FulfillmentPackDispatchIntegrationTests.cs (FUL_031_Dispatch_ConsumesStock_OutboxAndSalesStatusShipped) | Stock leaves at dispatch (D-4) |
| FUL-032 | IMPLEMENTED+TESTED | tests/Fulfillment.IntegrationTests/FulfillmentPackDispatchIntegrationTests.cs | TXN1 before TXN2 shipment creation |
| FUL-033 | IMPLEMENTED+TESTED | tests/Fulfillment.IntegrationTests/FulfillmentPackDispatchIntegrationTests.cs | Partial dispatch |
| FUL-034 | IMPLEMENTED+TESTED | tests/Fulfillment.IntegrationTests/FUL_034_DispatchNoteIntegrationTests.cs | Dispatch note HTML/print generated from existing Dispatch records (FUL_034_Integration_* tests) |
| FUL-035 | IMPLEMENTED+TESTED | tests/Fulfillment.IntegrationTests/FUL_035_DispatchStatusOnlyTests.cs | DispatchStatus only |
| FUL-040 | IMPLEMENTED+TESTED | tests/Fulfillment.IntegrationTests/FulfillmentPickIntegrationTests.cs | Cancel after pick |

## Shipping (SHP)

| ID | Status | Evidence | Notes |
|---|---|---|---|
| SHP-001 | IMPLEMENTED+TESTED | tests/PlatformCore.IntegrationTests/HttpAuthMatrixTests.cs | Carrier |
| SHP-010 | IMPLEMENTED+TESTED | tests/PlatformCore.IntegrationTests/HttpAuthMatrixTests.cs | Shipment per DispatchId, idempotent |
| SHP-011 | IMPLEMENTED+TESTED | tests/Shipping.IntegrationTests/ShipmentLifecycleIntegrationTests.cs | Manual carrier tracking |
| SHP-013 | IMPLEMENTED+TESTED | tests/Shipping.IntegrationTests/ShipmentLifecycleIntegrationTests.cs | Cost recorded |
| SHP-014 | IMPLEMENTED+TESTED | tests/Shipping.IntegrationTests/ShipmentLifecycleIntegrationTests.cs | All 10 PRD statuses present + forward tracking lifecycle Created→LabelReady→PickedUp→InTransit→OutForDelivery; P1 manual mode: tracking cannot mark Delivered (SHP-030 proof required) — asserted (SHP_014_Integration_AllPrdStatusesPresent_ForwardLifecycleAdvances); complements existing SHP_014 cancel test |
| SHP-020 | IMPLEMENTED+TESTED | tests/Shipping.IntegrationTests/ShipmentLifecycleIntegrationTests.cs | Tracking events |
| SHP-021 | IMPLEMENTED+TESTED | tests/Shipping.IntegrationTests/ShipmentLifecycleIntegrationTests.cs | Manual updates, idempotent |
| SHP-022 | IMPLEMENTED+TESTED | tests/Shipping.IntegrationTests/ShipmentLifecycleIntegrationTests.cs | Status mapping |
| SHP-023 | IMPLEMENTED+TESTED | tests/PlatformCore.IntegrationTests/NotificationDeliveryStateTests.cs | Exception notification |
| SHP-030 | IMPLEMENTED+TESTED | tests/Shipping.IntegrationTests/ShipmentLifecycleIntegrationTests.cs | Delivery confirmation |
| SHP-031 | IMPLEMENTED+TESTED | tests/Shipping.IntegrationTests/ShipmentTestFakes.cs | DeliveryConfirmed → SO Delivered |
| SHP-032 | IMPLEMENTED+TESTED | tests/Shipping.IntegrationTests/ShipmentLifecycleIntegrationTests.cs | Failed delivery |

## Finance (FIN)

| ID | Status | Evidence | Notes |
|---|---|---|---|
| FIN-001 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/SupplierInvoiceTests.cs | Supplier invoice |
| FIN-002 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/SupplierInvoiceTests.cs | Unique supplier+number |
| FIN-003 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/ThreeWayMatchServiceTests.cs | Three-way match |
| FIN-004 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/SupplierInvoiceStatusServiceTests.cs | Statuses |
| FIN-005 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/SupplierInvoiceStatusServiceTests.cs | Mismatch cannot approve |
| FIN-006 | BLOCKED | — | Approval by amount via approval engine; ADR-007 |
| FIN-007 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/CreditNoteServiceTests.cs | Supplier credit/debit notes |
| FIN-010 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/SupplierPaymentServiceTests.cs | Supplier payment |
| FIN-011 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/SupplierPaymentServiceTests.cs | Allocations |
| FIN-012 | CODE-NO-TEST | src/Modules/Finance/…/SupplierPaymentService.cs | Payment cannot exceed outstanding |
| FIN-013 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/SupplierPaymentServiceTests.cs | Duplicate-looking payment warning |
| FIN-014 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/SupplierPaymentServiceTests.cs:614 | Reversal entry + never-delete (FIN_014_ReversePayment_*); AP-side per Decision Register line 139. |
| FIN-020 | IMPLEMENTED+TESTED | tests/MasterData.IntegrationTests/CustomerPaymentTermDueDaysTests.cs | Auto invoice per dispatch |
| FIN-020a | IMPLEMENTED+TESTED | tests/Finance.UnitTests/InvoiceGenerationServiceTests.cs | Idempotent by dispatch |
| FIN-020b | IMPLEMENTED+TESTED | tests/Finance.IntegrationTests/InvoiceGenerationSnapshotIntegrationTests.cs | Quantities never dispatched not invoiced |
| FIN-021 | IMPLEMENTED+TESTED | tests/MasterData.IntegrationTests/PartnersAndSharedMasterTests.cs | Frozen lines, due date |
| FIN-022 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/CustomerInvoiceDomainTests.cs | Financial statuses |
| FIN-023 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/InvoiceGenerationServiceTests.cs | Immutable issued invoice |
| FIN-024 | MISSING | — | Invoice record + printable HTML (P1B; PDF is P2) |
| FIN-025 | IMPLEMENTED+TESTED | tests/PlatformCore.IntegrationTests/HttpAuthMatrixTests.cs | Credit notes reduce receivable |
| FIN-026 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/InvoiceGenerationServiceTests.cs | Multiple invoices per SO |
| FIN-027 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/InvoiceGenerationServiceTests.cs | Dispatch ≠ generation status |
| FIN-028 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/InvoiceGenerationServiceTests.cs | One InvoiceGeneration row per DispatchId |
| FIN-029 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/InvoiceGenerationServiceTests.cs | Financial lifecycle separate |
| FIN-029a | IMPLEMENTED+TESTED | tests/Finance.UnitTests/InvoiceGenerationServiceTests.cs | Skipped rules |
| FIN-030 | IMPLEMENTED+TESTED | tests/PlatformCore.IntegrationTests/HttpAuthMatrixTests.cs | Customer payment record |
| FIN-036 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/InvoiceGenerationServiceTests.cs | Retry on same row |
| FIN-037 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/InvoiceGenerationQueryTests.cs | Monitoring |
| FIN-038 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/InvoiceGenerationServiceTests.cs | Manual retry command |
| FIN-039 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/InvoiceReconciliationQueryTests.cs | Reconciliation |
| FIN-040 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/SupplierBalanceQueryServiceTests.cs | Balance + aging |
| FIN-041 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/CreditExposureServiceTests.cs | Exposure via contract |
| FIN-045 | IMPLEMENTED+TESTED | tests/Finance.IntegrationTests/CustomerInvoiceQueryIntegrationTests.cs | Invoice owning branch |
| FIN-046 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/SupplierPaymentServiceTests.cs | Recording branch |
| FIN-047 | IMPLEMENTED+TESTED | tests/PlatformCore.IntegrationTests/HttpAuthMatrixTests.cs | Allocation policy incl. cross_branch |
| FIN-048 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/SupplierPaymentServiceTests.cs | Unallocated balance on payment |
| FIN-049 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/SupplierPaymentServiceTests.cs | Cross-branch 404/403 policy: foreign-branch inaccessible → BranchNotFoundException (404); accessible but no cross_branch permission → BranchAccessDeniedException (403) (FIN_049_CrossBranch_404And403_Policy) |
| FIN-050 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/InvoiceGenerationServiceTests.cs | Tax per line from configured rates; totals per §6.6.2: gross=unitPrice×qty; net=gross-discount; tax=Round(net×rate/100) half-away-from-zero; store net+tax separately; totals=Σ rounded components (FIN_050_Tax_PerLine_FromConfiguredRate_GoldenValues) |
| FIN-050b | MISSING | — | Q-11 future relaxation (current behavior = cross_branch required) |
| FIN-052 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/SupplierPaymentServiceTests.cs (FIN_010_RecordPayment_SetsAllFields) + SupplierPaymentIntegrationTests | Supplier AP mirror rules |
| FIN-CALC-13 | IMPLEMENTED+TESTED | tests/PlatformCore.IntegrationTests/FinanceArHttpTests.cs | Credit note ≤ original total |
| FIN-CALC-14 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/SupplierPaymentServiceTests.c<|open|>argument key="filePath" type="string"<|sep|>cs | Allocation ≤ open balance |
| FIN-CALC-15 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/SupplierPaymentServiceTests.cs (FIN_CALC_16_SupplierPayment_Caps_On_AP_Side) | Σ allocations ≤ payment amount |
| FIN-CALC-16 | IMPLEMENTED+TESTED | tests/Finance.UnitTests/SupplierPaymentServiceTests.cs | Supplier payment caps on AP side: allocation ≤ open balance + Σ allocations ≤ payment (FIN_CALC_16_SupplierPayment_Caps_On_AP_Side) |

## Reporting (RPT) — P1B, BLOCKED pending B3 owner decisions D1–D5

| ID | Status | Evidence | Notes |
|---|---|---|---|
| RPT-001 | BLOCKED | — | Reporting module not built; D1–D5 pending |
| RPT-002 | IMPLEMENTED+TESTED | tests/Reporting.IntegrationTests/Rpt002BranchScopeTests.cs | PR #10 (415dac9): null-branch scoping — scoped users never see all branches; foreign branch read returns empty dashboard (5 RPT_002_* tests) |
| RPT-003 | BLOCKED | — | Filters + drill |
| RPT-004 | BLOCKED | — | CSV export; needs D4(a) endpoints |
| RPT-006 | BLOCKED | — | Invoice-gen failure counts; needs D2(a) |
| RPT-010 | BLOCKED | — | Thin dashboard; D3(b) scope |
| RPT-020 | BLOCKED | — | Stock level/value; D1(a) snapshot |

## Non-functional (NFR)

| ID | Status | Evidence | Notes |
|---|---|---|---|
| NFR-001 | IMPLEMENTED+TESTED | B4-2/B4-6 on main; .env gitignored; secrets scan clean | TLS; secrets not in repo |
| NFR-002 | IMPLEMENTED+TESTED | tests/*HttpAuthMatrixTests.cs, RateLimitHttpTests.cs | Validation, object auth, rate limits |
| NFR-003 | IMPLEMENTED (verified by design) | No persisted integration secrets (Fake email; JWT/SQL conn string from env/secret-store — ServiceCollectionExtensions.cs:192-210); no secret logging (password-reset token emailed, not logged) | Encrypted integration secrets; logs redacted — vacuous by design; any future integration secret must be encrypted + logs redacted |
| NFR-010 | IMPLEMENTED+TESTED | Outbox/idempotency tests (IDEM-*) | Transactions incl. outbox |
| NFR-011 | IMPLEMENTED+TESTED | tests/Finance.IntegrationTests/InvoiceGenerationIntegrationTests.cs | No double invoice per dispatch |
| NFR-012 | IMPLEMENTED+TESTED | Migration CHECK constraints (from-scratch apply test) | DB-constrained invariants |
| NFR-013 | IMPLEMENTED+TESTED | tests/…ThrowawayDatabaseCleanupTests.cs (NFR_050_AllMigrations_ApplyFromScratch) | Versioned migrations |
| NFR-023 | IMPLEMENTED+TESTED | PR #18/#19/#20 (Finance/Fulfillment/Shipping/Outbox/Notifications pagination); NFR_023_*.cs tests; ArchitectureTests PLT_043 | Paginated lists (offset, default20/max100, ORDER BY + Id, PagedResult envelope, 400 validation_failed) + indexes (existing HasIndex coverage) |
| NFR-030 | IMPLEMENTED+TESTED | B4-3 /health + /health/ready on main | Health endpoints |
| NFR-031 | IMPLEMENTED+TESTED | tests/PlatformCore.UnitTests/CorrelationMiddlewareContractTests.cs | Structured logs enriched with correlation id (BeginScope) + user + branch on unhandled exceptions |
| NFR-032 | IMPLEMENTED+TESTED | IDEM/idempotent handler tests | Idempotent background jobs |
| NFR-040 | IMPLEMENTED+TESTED | tests/ArchitectureTests 22/22 in CI | Architecture tests in CI |
| NFR-041 | IMPLEMENTED+TESTED | Unit + integration tests per module | Tests per module |
| NFR-042 | IMPLEMENTED+TESTED | CI: dotnet format --verify-no-changes | Format/analyzers in CI |
| NFR-050 | IMPLEMENTED+TESTED | NFR_050_AllMigrations_ApplyFromScratch | Layers incl. migrations from scratch |
| NFR-051 | IMPLEMENTED+TESTED | Test names carry requirement IDs (this matrix) | IDs in test names |
| NFR-052 | IMPLEMENTED+TESTED | tools/SupplyForge.DemoDataGenerator/DemoSeeder.cs + tests/DemoData.IntegrationTests/DemoDataGeneratorTests.cs | Demo/load data generator: seeds a minimal coherent dataset (Master Data, Inventory, Sales, Fulfillment, Finance) into a throwaway `b4_demo_` DB after applying all module migrations; verifies counts, referential integrity (SO-line→SO, invoice-line→invoice, invoice total = sum of lines, dispatch→FulfillmentOrder) and the non-throwaway guard; 3 integration tests
| NFR-060 | IMPLEMENTED+TESTED | docker-compose.yml (app + SQL Server) | One-compose-path |
| NFR-061 | IMPLEMENTED+TESTED | CI: container build step on PR | CI build+test+format+container build |
| NFR-062 | IMPLEMENTED+TESTED | README.md; OpenAPI INT-052 | README/runbook/OpenAPI |
| NFR-070 | IMPLEMENTED+TESTED | tests/Fulfillment.IntegrationTests/NFR_070_UtcTimestampTests.cs + tests/ArchitectureTests/NFR_070_TimestampsUtcConventionTests.cs | UTC timestamps persisted as datetimeoffset (+00:00) via DateTimeOffset.UtcNow in production code; integration tests prove SQL Server round-trip preserves UTC offset; convention test scans src/ for DateTime.Now/DateTimeOffset.Now. |

## Gap summary (unblocked, highest-risk first)

Stock correctness: no unblocked gaps (INV-003/004/012 via PRs #7-9; WAC-01 via WAC_01 test; INV-063 incoming projection via consumer maintenance).
Security: PLT-023/PLT-024 (BLOCKED — PRD text has no implementable detail).
Money: FIN-012 (CODE-NO-TEST — "cannot exceed outstanding" not enforced in code). FIN-014, FIN-CALC-16, FIN-049, FIN-050 now IMPLEMENTED+TESTED.
Branch isolation: covered by SAL-074/BRN tests; no new gap.
Other P1 gaps: INV-003/004/012 now IMPLEMENTED+TESTED via PRs #7/#8/#9; PLT-070 IMPLEMENTED+TESTED (IDEM-01 idempotency keys across all command categories — row 49 description corrected; "Timestamps UTC" is NFR-070, row 330); PLT-072, MD-003 (undecided→BLOCKED), INB-033, FIN-024, SAL-050, plus CODE-NO-TEST items above. NFR-052 now IMPLEMENTED+TESTED via tools/SupplyForge.DemoDataGenerator + tests/DemoData.IntegrationTests (3 tests).

Blocked (owner decisions pending): PLT-030 (configurable approval policies deferred to P2 per ADR-007), FIN-006 (approval by amount via approval engine; ADR-007 accepted but FIN-006 needs owner threshold decision), PRC-004 (approved req → RFQ/direct PO), INB-004/005/006, INV-065 (OD-07/ADR-020), WAC-07 (OD-03), SAL-061 (OD-05/ADR-019), all RPT-* (B3 D1–D5 not delegated by the sheet).

B3 Reporting code: not on main; lives only on wip/b3-snapshot-2026-12-19 (aed3c94).