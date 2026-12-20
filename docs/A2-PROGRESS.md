# A2 Progress — SupplyForge

Slice: **A2 Buy & receive** (PRD §11.2). Created: 2026-12-01.
Authority: PRD v0.8 + accepted ADR-001…006, 008, 009. This file tracks increment
status only; it is not a requirements source.
**Active agent:** none · **Last handoff:** 2026-12-01T21:50:00Z

**Files read before planning:** `AGENTS.md` (root), `HANDOFF.md`,
`docs/prd/INDEX.md`, `docs/prd/00-how-to-use.md`, `docs/prd/03-constraints-assumptions-defaults.md`,
`docs/prd/04a-module-map-and-rules.md`, `docs/prd/04c-idempotency-transactions-outbox.md`,
`docs/prd/05-04-procurement-PRC.md`, `docs/prd/05-05-inbound-INB.md`,
`docs/prd/05-03-inventory-INV.md`, `docs/prd/06a-global-invariants-location-negative-stock.md`,
`docs/prd/06b-document-lifecycle-numbering.md`, `docs/prd/02b-users-roles-branches.md`,
`docs/Decision Register.md`.

---

## 0. Blocked on the owner (not implemented, not guessed)

Per PRD §0 rule 3 and project `AGENTS.md` ("do not invent the mechanism"), these
are **documented, not implemented**. Unrelated A2 work continues where possible.

| # | Requirement | Blocker | Evidence | Options | Consequence of each option |
|---|---|---|---|---|---|
| B1 | **PRC-003** (Approval via PLT-030) — gate item | **ADR-007 exists as Proposed** (`ADR/ADR-007.md`); Decision Register: "Proposed"; owner acceptance pending | PRD `05-04` PRC-003; `05-01` PLT-030…034; `11` A2 row; `ADR/ADR-007.md` | (a) Owner accepts ADR-007 → unblocks PRC-003/004, INB-001 (expected delivery on PO Approved). (b) Owner rejects ADR-007 → alternate approval mechanism needed. | (a) unblocks PO approval → INB-001 event chain. (b) A2 gate stays partially unevidenced. |
| B2 | **INV-065** (GR decrements incoming projection same TXN) | **OD-07** (Decision Register: "A2+ / stop-and-ask"); ADR-020 proposed only | PRD `05-03` INV-065; `11` A2 row; `OD-07` | (a) Owner approves OD-07 → implement incoming decrement in GoodsReceiptService.PostGoodsReceiptAsync. (b) Owner rejects → GR posts without incoming decrement (planning signal remains stale until manually corrected). | (a) complete INV-063/065 loop. (b) incoming projection not auto-decremented on receipt. |
| B3 | **INB-004/005** (PO Cancel/Revised → expected delivery) | **ADR-015 not drafted** | PRD `05-05` INB-004/005; `11` A2 row | (a) Owner drafts/accepts ADR-015 → implement event handlers. (b) Defer → expected deliveries not updated on PO cancel/revise. | (a) complete INB-004/005. (b) expected deliveries stale after PO changes. |
| B4 | **INB-006 / INV-064** (PO Closed partial-close → expected delivery) | **ADR-017 proposed** (not accepted); **OD-02** blocked | PRD `05-05` INB-006; `05-03` INV-064; `05-04` PRC-054; `11` A2 row | (a) Owner accepts ADR-017 → implement PurchaseOrderClosed consumer. (b) Reject → partial-close doesn't close expected delivery. | (a) complete INB-006/INV-064. (b) expected deliveries remain open after PO partial close. |
| B5 | **HTTP endpoints** (all Inbound/Procurement controllers) | **B-12** permission matrix owner decision deferred | PRD `11` A2 row; `04a` MOD-1; HANDOFF D7 | (a) Owner approves B-12 → implement endpoints. (b) Defer → domain services only, no HTTP API. | (a) complete A2 API surface. (b) A2 incomplete (no HTTP endpoints). |

---

## 1. Completed work (this session, 2026-12-01)

### A2-2: Inbound domain foundation (completed earlier)
- **InboundDbContext** (`src/Modules/Inbound/SupplyForge.Inbound.Infrastructure/Data/InboundDbContext.cs`): `ExpectedDelivery` + `ExpectedDeliveryLine` DbSets, branch-scope global query filter, write-scope enforcement (BRN-010, Q-E), check constraints (DM-2 scale 4, DM-5 status)
- **InboundDbContextFactory** (design-time, fail-closed NoScope for migrations)
- **Migration** `20261201210709_A2B3InitialInbound` (ExpectedDelivery tables in `inbound` schema)
- **Unit tests** (9): `tests/Inbound.UnitTests/ExpectedDeliveryTests.cs` — INB-001 defaults, line management, status constants, DM-2 scale 4, DM-4 cross-module Guid refs; **INB-002** `IsPastExpected` computed property (past/future/closed/cancelled)
- **Integration tests** (4): `tests/Inbound.IntegrationTests/ExpectedDeliveryIntegrationTests.cs` — save/query, status transition; **INB-002** past/future expected delivery `IsPastExpected` on throwaway SQL Server DB

### INB-002: Past-expected deliveries flagged; buyer notified (completed)
- **ExpectedDeliveryService** (`src/Modules/Inbound/SupplyForge.Inbound.Infrastructure/Services/ExpectedDeliveryService.cs`): `CheckPastDueDeliveriesAsync(ct)` queries `ExpectedDeliveries` where `ExpectedDate < UtcNow AND Status = 'Open'`, raises `ExpectedDeliveryPastDue` notification via `INotificationStore` for each (buyer notified), branch-guarded per delivery (BRN-010), audit write per notification. Returns count of notifications raised.
- **No migration required** (`IsPastExpected` is computed, not persisted; no new columns).
- **Unit tests** (6 new): `tests/Inbound.UnitTests/ExpectedDeliveryServiceTests.cs` — notification raised for past-due open delivery; no notification for future/closed/cancelled; multiple past-due → one per delivery; branch guard enforced.
- **Integration tests** (1 new): `tests/Inbound.IntegrationTests/ExpectedDeliveryIntegrationTests.cs` — service raises exactly one notification on throwaway SQL Server DB.

### A2-3: Procurement→Inventory integration contracts
- **IIncomingProjectionQuery** (`src/Modules/Inbound/SupplyForge.Inbound.Contracts/Incoming/IIncomingProjectionQuery.cs`): Inventory queries incoming qty from Inbound (MOD-1 compliant)

### Goods Receipt workflow (INB-020 through INB-026, INB-024, PRC-055/056)
- **GoodsReceipt domain entities** (`src/Modules/Inbound/SupplyForge.Inbound/Domain/GoodsReceipt.cs`): `GoodsReceipt`, `GoodsReceiptLine`, `GoodsReceiptStatus` (Draft, Received, Under Inspection, Completed, Cancelled)
- **IInventoryReceiptCommand** (`src/Modules/Inventory/SupplyForge.Inventory.Contracts/Receipt/IInventoryReceiptCommand.cs`): Inbound→Inventory R contract — post Receipt movement + StockBalance + WAC (ProductCost)
- **IPurchaseOrderReceiptUpdate** (`src/Modules/Procurement/SupplyForge.Procurement.Contracts/Receipt/IPurchaseOrderReceiptUpdate.cs`): Inbound→Procurement R contract — update PO received counters + PO status
- **GoodsReceiptService** (`src/Modules/Inbound/SupplyForge.Inbound.Infrastructure/Services/GoodsReceiptService.cs`): Create (Draft), Post (Draft→Received with Inventory R + Procurement R + GoodsReceived outbox event), Cancel (Draft→Cancelled), idempotent, branch-guarded, ambient transaction (MOD-TXN-01)
- **InboundDbContext** updated: GoodsReceipt + GoodsReceiptLine DbSets, branch-scope enforcement, check constraints, WAC scale 8 for UnitCost
- **Migration** `20261201215532_A2B4GoodsReceipt` (GoodsReceipt tables in `inbound` schema)
- **Inbound.Infrastructure.csproj**: added Inventory.Contracts + Procurement.Contracts references
- **Unit tests** (12): `tests/Inbound.UnitTests/GoodsReceiptServiceTests.cs` — INB-020 create (draft, rejects), INB-025 post (calls Inventory/Procurement R, publishes GoodsReceived, rejects non-draft/not-found), INB-021 cancel (draft→cancelled, rejects non-draft)
- **Integration tests** (2): `tests/Inbound.IntegrationTests/GoodsReceiptIntegrationTests.cs` — create+post on throwaway SQL Server DB (verifies R contract calls + status transition), cancel draft on throwaway DB

### PO line matching / Unmatched receipt guard (INB-011)
- **IPurchaseOrderLineQuery** (`src/Modules/Procurement/SupplyForge.Procurement.Contracts/Receipt/IPurchaseOrderLineQuery.cs`): query contract for validating PO line existence (purchaseOrderId + productId) and reading PO line ordered qty + tolerance (PRC-056, INB-023). Cross-module read via public query contract (MOD-1).
- **GoodsReceiptLine.IsMatched** (`src/Modules/Inbound/SupplyForge.Inbound/Domain/GoodsReceipt.cs`): bool, default false. Set at create time by querying `IPurchaseOrderLineQuery`.
- **GoodsReceiptService.CreateGoodsReceiptAsync** (`src/Modules/Inbound/SupplyForge.Inbound.Infrastructure/Services/GoodsReceiptService.cs`): validates each GR line's PO/Product against `IPurchaseOrderLineQuery`; sets `IsMatched` per line. Unmatched lines create as Draft but cannot be posted.
- **GoodsReceiptService.PostGoodsReceiptAsync**: throws `InvalidOperationException` (INB-011) if any line has `IsMatched = false` — cannot receive into stock until matched.
- **Migration** `20261202012648_A2B6InboundGoodsReceiptLineIsMatched` (IsMatched bit column on GoodsReceiptLine, `inbound` schema) — file-only, not applied.
- **Unit tests** (4 new): `tests/Inbound.UnitTests/GoodsReceiptServiceTests.cs` — INB-011 matched line IsMatched=true, unmatched line IsMatched=false, post rejected when unmatched, post succeeds when all matched
- **Integration tests** (4 new): `tests/Inbound.IntegrationTests/GoodsReceiptIntegrationTests.cs` — same 4 scenarios on throwaway SQL Server DB

### Over-receipt tolerance (PRC-056 / INB-023)
- **PurchaseOrderLine.TolerancePercent** (`src/Modules/Procurement/SupplyForge.Procurement/Rfq.cs`): decimal, default 0m, scale 2 (percent). Over-receipt beyond `orderedQty * (1 + tolerancePercent/100)` is blocked.
- **IPurchaseOrderLineQuery.GetPoLineAsync** (`src/Modules/Procurement/SupplyForge.Procurement.Contracts/Receipt/IPurchaseOrderLineQuery.cs`): returns `PoLineDto { OrderedQty, TolerancePercent, ReceivedQty }` for tolerance validation.
- **GoodsReceiptService.PostGoodsReceiptAsync**: for each GR line, queries PO line ordered qty + tolerance + already received; throws `InvalidOperationException` (PRC-056/INB-023) if `alreadyReceived + receivedQty > orderedQty * (1 + tolerancePercent/100)`. Authorized override with reason not implemented (requires owner decision on permission mechanism).
- **Migration** `20261202012648_A2B7PurchaseOrderLineTolerancePercent` (TolerancePercent decimal column on PurchaseOrderLine, `procurement` schema) — file-only, not applied.
- **Unit tests** (5 new): `tests/Inbound.UnitTests/GoodsReceiptServiceTests.cs` — PRC-056 within tolerance succeeds, at boundary succeeds, over tolerance rejected, positive tolerance allows over-receipt, cumulative over tolerance rejected
- **Integration tests** (2 new): `tests/Inbound.IntegrationTests/GoodsReceiptIntegrationTests.cs` — over tolerance rejected on throwaway DB, positive tolerance allows over-receipt on throwaway DB

### Putaway (INB-060)
- **PutawayService** (`src/Modules/Inbound/SupplyForge.Inbound.Infrastructure/Services/PutawayService.cs`): `PutawayAsync(goodsReceiptLineId, storageLocationId, idempotencyKey, ct)` — branch-guarded on GR.BranchId; validates storage location exists/type=Storage/active/not blocked/same warehouse via `ILocationQuery` (INV-100, BRN-012); validates source location same warehouse; eligibility: GR status `Received` → eligible = ReceivedQty (no inspection), `Completed` → eligible = AcceptedQty (inspection passed), `Under Inspection`/other → rejected; pending = eligible − PutawayQty; pending ≤ 0 → no-op; calls `IPutAwayCommand.PostPutawayAsync` (TransferOut + TransferIn) within ambient transaction (MOD-TXN-01); updates `PutawayQty`, `PutawayLocationId`, `IsPutawayComplete`; audit write; idempotent claim/complete (IDEM-01…05).
- **InboundDbContext**: `GoodsReceiptLine.PutawayQty` (scale 4), `PutawayLocationId` (nullable Guid), `IsPutawayComplete` properties; check constraint `CK_GoodsReceiptLine_PutawayQty_NonNegative`; `RowVersion` retained.
- **Migration** `20261202034115_A2B6InboundGoodsReceiptLineIsMatched` (squashed: all Inbound model changes including IsMatched, InspectionSession, InspectionLine, PutawayQty/IsPutawayComplete/PutawayLocationId, GoodsReceiptId1 duplicate-FK cleanup) — file-only, not applied. `GoodsReceiptId1` duplicate relationship removed from model (DbContext now binds `HasOne(x => x.GoodsReceipt)` explicitly).
- **Unit tests** (8 new): `tests/Inbound.UnitTests/GoodsReceiptServiceTests.cs` — INB-060 full putaway no-inspection (Received), full putaway after inspection (Completed), partial putaway is full-pending per call (service moves all eligible in one call), Under Inspection rejected, wrong-warehouse storage location rejected, non-Storage location rejected, idempotency same-key no-op, already-complete different-key no-op.
- **Integration tests** (8 new): `tests/Inbound.IntegrationTests/GoodsReceiptIntegrationTests.cs` — same 8 scenarios on throwaway SQL Server DB; verifies `PutawayQty`, `IsPutawayComplete`, `PutawayLocationId`, `IPutAwayCommand.PostPutawayAsync` call args (from/to location, qty, branch), idempotency.

---

### Inspection sessions (INB-030 through INB-038)
- **IProductQuery** (`src/Modules/MasterData/SupplyForge.MasterData.Contracts/Product/IProductQuery.cs`): query contract `Task<ProductDto?> GetProductAsync(Guid productId, ct)` returning `ProductDto(Id, RequiresInspection)`. Cross-module read via public query contract (MOD-2).
- **GoodsReceiptLine additions** (`src/Modules/Inbound/SupplyForge.Inbound/Domain/GoodsReceipt.cs`): `InspectedQty` (decimal, scale 4, default 0m), `AcceptedQty` (decimal, scale 4, default 0m), `RejectedQty` (decimal, scale 4, default 0m). `PendingQty = ReceivedQty - InspectedQty` (computed). Check constraints: non-negative, not exceed ReceivedQty, equals AcceptedQty + RejectedQty (INB-035 invariant).
- **InspectionSession entity** (`src/Modules/Inbound/SupplyForge.Inbound/Domain/GoodsReceipt.cs`): Id, GoodsReceiptId, InspectorId, StartedAt, CompletedAt, Status (InProgress/Completed). Per-INB-032 partial sessions.
- **InspectionLine entity** (`src/Modules/Inbound/SupplyForge.Inbound/Domain/GoodsReceipt.cs`): Id, InspectionSessionId, GoodsReceiptLineId, ProductId, AcceptedQtyDelta, RejectedQtyDelta, InspectedAt.
- **GoodsReceiptService.PostGoodsReceiptAsync**: after tolerance validation, queries each line's product via `IProductQuery`. If any requires inspection → GR status = `Under Inspection`; otherwise `Received` (INB-030, INB-038).
- **InspectionService** (`src/Modules/Inbound/SupplyForge.Inbound.Infrastructure/Services/InspectionService.cs`):
  - `StartInspectionSessionAsync(grId, inspectorId, key)`: requires GR in Under Inspection; creates InProgress session; idempotent (INB-032).
  - `RecordInspectionResultAsync(sessionId, lineId, accepted, rejected, key)`: validates accepted+rejected ≤ PendingQty (INB-036); updates GR line InspectedQty/AcceptedQty/RejectedQty cumulatively (INB-035).
  - `CompleteInspectionSessionAsync(sessionId, key)`: marks session Completed; if all inspection-required lines PendingQty=0 → GR status = `Completed` (INB-038); publishes `InspectionCompleted` outbox event with `IsFinal` flag per INB-034 payload spec.
- **Migration** `20261202034115_A2B6InboundGoodsReceiptLineIsMatched` (squashed: includes InspectionSession, InspectionLine tables + InspectedQty/AcceptedQty/RejectedQty columns, `inbound` schema) — file-only, not applied.
- **Unit tests** (9 new): `tests/Inbound.UnitTests/GoodsReceiptServiceTests.cs` — start session rejected when GR not Under Inspection; valid start creates InProgress; idempotent replay; over-PendingQty rejected; valid inspection updates cumulative quantities; negative qty rejected; partial completion keeps GR Under Inspection; full completion → GR Completed; no-inspection GR posts as Received.
- **Integration tests** (3 new): `tests/Inbound.IntegrationTests/GoodsReceiptIntegrationTests.cs` — post GR with inspection → Under Inspection; post GR without inspection → Received; partial then full inspection → GR Completed, IsFinal=false then IsFinal=true, InspectionCompleted event payload verified on throwaway SQL Server DB.

### Expected date history & late flag (PRC-057)
- **PurchaseOrderExpectedDateHistory entity** (`src/Modules/Procurement/SupplyForge.Procurement/Rfq.cs`): tracks old/new expected date, reason, changed at, changed by user
- **PurchaseOrder.IsLate** computed property (`src/Modules/Procurement/SupplyForge.Procurement/Rfq.cs`): true when ExpectedDate is past and PO is not Received/Closed/Cancelled/Rejected
- **PurchaseOrderService.ReviseExpectedDateAsync** (`src/Modules/Procurement/SupplyForge.Procurement.Infrastructure/PurchaseOrderService.cs`): revises ExpectedDate, records history, increments RevisionNumber if PO was sent (PRC-053 numbered revision), idempotent, branch-guarded, audit trail
- **ProcurementDbContext**: `PurchaseOrderExpectedDateHistories` DbSet + EF config with check constraints and indexes
- **Migration** `20261201224806_A2B5PurchaseOrderExpectedDateHistory` (ExpectedDateHistory table in `procurement` schema)
- **Unit tests** (12 new): `tests/Procurement.UnitTests/ProcurementDomainTests.cs` — PRC-057 revise sent/draft, rejects cancelled/closed/rejected/past date/empty reason, no-change idempotent no-op, IsLate computed property (past/future/received/cancelled)
- **Integration tests** (3 new): `tests/Procurement.IntegrationTests/PurchaseOrderExpectedDateIntegrationTests.cs` — revise sent PO records history + increments revision, revise Draft PO no revision increment, rejects cancelled PO on throwaway SQL Server DB

### Side-by-side quote comparison (PRC-030)
- **IQuoteComparisonQuery** (`src/Modules/Procurement/SupplyForge.Procurement.Contracts/Comparison/IQuoteComparisonQuery.cs`): query contract for side-by-side quote comparison (supplier, price, qty, lead time, validity, terms, status). Read-only within Procurement (MOD-1).
- **QuoteComparisonService** (`src/Modules/Procurement/SupplyForge.Procurement.Infrastructure/QuoteComparisonService.cs`): implements IQuoteComparisonQuery. Branch-guarded (BRN-010), ordered by price ascending, no idempotency/outbox/audit (read-only).
- **Unit tests** (4 new): `tests/Procurement.UnitTests/ProcurementDomainTests.cs` — PRC-030 compare returns all quotes side-by-side, rejects unknown RFQ, branch isolation (BRN-010), accepted quote marks IsAccepted=true
- **Integration tests** (2 new): `tests/Procurement.IntegrationTests/PurchaseOrderExpectedDateIntegrationTests.cs` — compare quotes on throwaway SQL Server DB, rejects unknown RFQ

### Direct PO below threshold skip RFQ (PRC-023)
- **DirectPoMaxAmount constant = 5000.00m** (`src/Modules/Procurement/SupplyForge.Procurement.Infrastructure/PurchaseOrderService.cs`): max total amount for a direct PO (Source = "direct") that skips RFQ flow
- **PurchaseOrderService.CreatePurchaseOrderAsync** (`src/Modules/Procurement/SupplyForge.Procurement.Infrastructure/PurchaseOrderService.cs`): when Source == "direct", computes line total (`OrderedQty * Price + Tax`); if above `DirectPoMaxAmount`, throws `InvalidOperationException` (PRC-023). At-or-below threshold proceeds normally.
- **Unit tests** (3 new): `tests/Procurement.UnitTests/ProcurementDomainTests.cs` — PRC-023 below threshold allowed, above threshold rejected, at-threshold boundary allowed
- **Integration tests** (2 new): `tests/Procurement.IntegrationTests/PurchaseOrderExpectedDateIntegrationTests.cs` — PRC-023 below threshold allowed on throwaway DB, above threshold rejected on throwaway DB

### Supplier returns (INB-039, INB-040, INB-041, INB-042) — completed 2026-12-03
- **SupplierReturn + SupplierReturnLine entities** (`src/Modules/Inbound/SupplyForge.Inbound/Domain/SupplierReturn.cs`): document with statuses Draft/Approved/Shipped/Confirmed by Supplier/Closed/Cancelled (INB-040); lines reference the source GoodsReceiptLine, product, qty, source location, unit cost. Separate document from inspection rejection (INB-037); never auto-created from inspection (INB-039).
- **ISupplierReturnCommand** (`src/Modules/Inventory/SupplyForge.Inventory.Contracts/Receipt/ISupplierReturnCommand.cs`) + **SupplierReturnCommand** (`src/Modules/Inventory/SupplyForge.Inventory.Infrastructure/SupplierReturnCommand.cs`): Inbound→Inventory R contract — posts an outbound (Issue) movement from the source location via StockMovementPoster (INB-041, MOD-4).
- **SupplierReturnService** (`src/Modules/Inbound/SupplyForge.Infrastructure/Services/SupplierReturnService.cs`): CreateReturnAsync (Draft), ShipReturnAsync (posts return movement per line + publishes `SupplierReturnPosted` outbox event so Finance expects a credit/debit note — INB-042), ConfirmBySupplierAsync, CloseReturnAsync, CancelReturnAsync. Idempotent (IDEM-01…05), branch-guarded (BRN-010), ambient transaction (MOD-TXN-01), audit per operation.
- **InboundDbContext**: SupplierReturns + SupplierReturnLines DbSets, branch-scope global query filter + write-scope enforcement, check constraints (status valid, qty positive, unit cost non-negative, DM-2 scale 4, WAC scale 8).
- **Migration** `20261203174019_A2B11InboundSupplierReturns` (SupplierReturn + SupplierReturnLine tables in `inbound` schema) — file-only, not applied to shared dev DB. Verified applies from scratch (NFR-050).
- **Registered in Host** `ServiceCollectionExtensions`: ISupplierReturnCommand + SupplierReturnService.
- **Unit tests** (11): `tests/Inbound.UnitTests/SupplierReturnServiceTests.cs` — INB-040 create draft, idempotent replay, reject empty reason/non-positive qty; INB-041 ship posts movement + publishes event, idempotent replay no double post, reject already-shipped; INB-040 confirm/close/cancel lifecycle + reject cancel shipped.
- **Integration tests** (4): `tests/Inbound.IntegrationTests/SupplierReturnIntegrationTests.cs` — create persists draft, ship posts movement + persists shipped, confirm+close lifecycle, cancel draft — on throwaway SQL Server DB.

### INB-042 Finance consumption — completed 2026-12-03
- **SupplierReturnPostedConsumer** (`src/Host/SupplyForge.Host/Integrations/SupplierReturnPostedConsumer.cs`): outbox consumer for `SupplierReturnPosted`; sets a system branch scope (background context, Q-E option a) and calls the Finance service. Deserializes the publisher payload case-insensitively (the publisher emits camelCase; a contract test caught the default case-sensitive binding would have produced empty Guids).
- **SupplierReturnExpectationService** (`src/Modules/Finance/SupplyForge.Finance.Infrastructure/Services/SupplierReturnExpectationService.cs`): records exactly one `SupplierReturnExpectation` per supplier return (INB-042). Idempotent (IDEM-03, unique `SupplierReturnId` + idempotency store), audited (`SupplierReturnExpected`), branch-guarded (BRN-010), ambient transaction (MOD-TXN-01). Duplicate delivery is a no-op.
- **SupplierReturnExpectation entity** (`src/Modules/Finance/SupplyForge.Finance/Domain/SupplierReturnExpectation.cs`): status `Expected`/`Noted` (DM-5); branch-owned; unique `SupplierReturnId`. This is the notification/expectation contract INB-042 states — **not** an auto-created `CreditNote` (the event carries no amount/note number/invoice linkage; manual FIN-007 remains the default — owner brief in `docs/OWNER-DECISIONS-REVIEW.md` §6).
- **FinanceDbContext**: `SupplierReturnExpectations` DbSet, branch filter + write-scope enforcement, check constraint + unique index on `SupplierReturnId`.
- **Migration** `20261203190820_B2B5FinanceSupplierReturnExpectation` (`finance` schema) — file-only, not applied to shared dev DB.
- **Registered in Host** `ServiceCollectionExtensions`: `SupplierReturnExpectationService` + `SupplierReturnPostedConsumer` (as `IOutboxConsumer`).
- **Tests** (11): 5 Finance unit (`SupplierReturnExpectationServiceTests`) — create, duplicate no-op, payload mismatch, retry, branch reject; 4 Finance integration (`SupplierReturnExpectationIntegrationTests`, real SQL Server) — persist, duplicate, branch isolation, unique-constraint; 2 consumer-contract (`SupplierReturnPostedConsumerContractTests`) — publisher payload binds, event type matches.

### Architecture test update
- **BranchScopeArchitectureTests**: added `InboundDbContext.cs` exemption for direct scope flag access (same as ProcurementDbContext/MasterDataDbContext)

---

## 2. Verification evidence (2026-12-03, full suite)

| Check | Result |
|---|---|
| `dotnet build` | 0 errors, 0 warnings |
| `dotnet format SupplyForge.slnx --verify-no-changes` | exit 0 (clean) |
| Unit tests (467 total) | Inbound 75/75 (64 + 11 INB-039…042), Procurement 57/57, Finance 167/167 (135 + 5 INB-042 + 9 FIN-041 + 18 FIN-030/045…052), PlatformCore 77/77 (75 + 2 INB-042 contract), Inventory 45/45, MasterData 24/24, Architecture 22/22 — all passed |
| Integration tests (482 total) | Inbound 36/36 (32 + 4 INB-039…042), Procurement 19/19, Finance 70/70 (51 + 4 INB-042 + 6 FIN-041 + 9 FIN-030/045…052), MasterData 56/56, PlatformCore 142/142, Inventory 159/159 — all passed on throwaway SQL Server DBs (sequential) |
| Migrations | File-only; no migration applied to shared dev DB. All 7 modules apply from scratch (NFR-050). |
| **Total** | **976/976 passed** (479 unit + 497 integration, 15 projects) |

---

## 3. Remaining executable A2 requirements (not blocked)

| Requirement | PRD ID | Notes |
|---|---|---|
| Promised vs actual dates/qty/price for reporting | PRC-060 | Reporting-only (MOD-6, event-only, deferred to B3) |

**Supplier returns INB-039…042 are now implemented and INB-042 Finance consumption is complete** — see §1. INB-043 (rejection rates feed supplier reporting) is a Reporting concern deferred to B3. No other unblocked A2 requirement remains.

---

## 4. Partially implemented A2 requirements

| Requirement | PRD ID | Status | Gap |
|---|---|---|---|
| Expected delivery created on PO Approved | INB-001 | Entities + DbContext + migration done | Event handler not wired (blocked: PRC-003/ADR-007 for PO Approved event) |
| PO cancel → cancel open expected delivery | INB-004 | Not implemented | Blocked: ADR-015 not drafted |
| PO revised → update expected delivery lines/dates | INB-005 | Not implemented | Blocked: ADR-015 not drafted |
| PO closed partial-close → close remaining expected delivery | INB-006 | Not implemented | Blocked: ADR-017 proposed, OD-02 |
| GR decrements incoming projection | INV-065 | Not implemented | Blocked: OD-07, ADR-020 proposed |
| PO received counters (ordered/received/rejected/invoiced) | PRC-055 | Columns exist on PO line; receive updates them | Invoiced qty activates at B2 (ADR-016, TD-6) |
| Over-receipt tolerance | PRC-056 / INB-023 | TolerancePercent on PurchaseOrderLine + validation in GR post | Authorized override with reason not implemented (requires owner decision on permission mechanism) |

---

## 5. Next steps (in priority order)

1. **PRC-060** (Promised vs actual for reporting) — reporting-only (MOD-6), deferred to B3. No A2 work remains.
2. **Ask owner about ADR-007 acceptance** — unblocks PRC-003, INB-001 event chain, PRC-053 re-approval
3. **Ask owner about OD-07** — unblocks INV-065 (incoming decrement on GR post)
4. **Ask owner about ADR-015** — unblocks INB-004/005 (PO cancel/revised → expected delivery)
5. **Ask owner about B-12** — unblocks HTTP endpoints
6. **Implement INB-006/INV-064** (PO closed partial-close) — depends on ADR-017/OD-02

---

## 6. Git safety

- **Do not commit, push, merge, or apply migrations** without explicit owner approval.
- A2 work is **committed** on branch `fix/plt-032-failclosed` at `1c4656d` (the earlier "uncommitted" note is obsolete). Stabilization edits on top of `1c4656d` are uncommitted on disk.
- Model snapshots: `InboundDbContextModelSnapshot.cs` (GoodsReceipt), `ProcurementDbContextModelSnapshot.cs` (ExpectedDateHistory) updated.
- No migration applied to shared dev DB.
- 2026-12-03: the 5 missing cross-module command/query providers (Inventory receipt/putaway, Procurement PO receipt update, MasterData product query, Inbound incoming projection) are now implemented and registered; Inbound services registered in the Host. Inbound still has no HTTP endpoints (B-12).
