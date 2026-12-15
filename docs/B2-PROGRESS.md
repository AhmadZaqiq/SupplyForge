# B2-PROGRESS.md — B2 Accounts Payable / Receivable Progress

## Scope
B2 covers AP/AR depth (FIN-001…014, FIN-040…052) and customer invoice lifecycle (FIN-020…026 already in B1). Work only on assigned slice; no P2/P3.

## Completed

### FIN-001 (P1B) — Supplier invoice record
- Entity: SupplierInvoice (supplier, invoice number, date, due date, lines, tax, total, branch, PoId, ReceiptId)
- Entity: SupplierInvoiceLine (qty, unit price, discount, tax, line total)
- Unique index on (SupplierId, InvoiceNumber)
- Check constraint on valid statuses
- DbSets + branch-scope filter + write enforcement in FinanceDbContext
- Migration `B2B1FinanceSupplierInvoices` (file-only)
- 8 unit + SQL Server integration tests passing

### FIN-002 (P1B) — Same supplier + invoice number unique
- Unique index enforcement verified via integration test (duplicate rejected, different supplier allowed)

### FIN-003 (P1B) — Three-way match
- ThreeWayMatchService: MatchInvoiceAsync compares invoice line vs PO price vs accepted received qty within tolerance
- Sets per-line MatchStatus/IsPriceMatch/IsQtyMatch/MatchReason and overall invoice Status (Draft/Matched/Mismatch)
- Cross-module reads via IPurchaseOrderLineQuery + IAcceptedQtyQuery contracts (MOD-1)
- Migration `B2B2FinanceSupplierInvoiceLineMatch` (file-only)
- 8 unit + 5 integration tests passing on SQL Server

### FIN-004 (P1B) — Supplier invoice status lifecycle
- SupplierInvoiceStatusService enforces valid state transitions:
  - Draft → Matched/Mismatch (via ThreeWayMatchService)
  - Matched → Approved (finance.invoice.approve)
  - Matched → Disputed (finance.invoice.dispute)
  - Matched → Cancelled (finance.invoice.cancel)
  - Mismatch → Approved (finance.invoice.approve + override + reason, FIN-005)
  - Approved → Partially Paid / Paid (finance.payment.record)
  - Partially Paid → Paid (finance.payment.record)
  - Disputed → Matched / Cancelled
  - All backward/terminal transitions blocked
- Permission checks, branch isolation, audit, ambient transaction
- Permission codes added: FinanceInvoiceApprove, FinanceInvoiceDispute, FinanceInvoiceCancel, FinancePaymentRecord
- Registered in Host ServiceCollectionExtensions as scoped
- 24 unit + 8 integration tests passing on SQL Server

### FIN-040 (P1B) — Supplier balance & aging
- SupplierBalanceQueryService: computes outstanding balance per supplier from SupplierInvoice data
- Aging buckets based on DueDate vs as-of date: current, 1–30, 31–60, 61–90, 90+
- Excludes Paid and Cancelled invoices from balance
- Optional as-of date parameter for historical view
- Branch isolation via FinanceDbContext global query filter (BRN-010/BRN-012)
- Registered in Host ServiceCollectionExtensions as scoped
- 13 unit + 5 integration tests passing on SQL Server

### FIN-007 (P1B) — Supplier credit/debit notes
- CreditNote domain: CreditNoteType (Credit/Debit), CreditNoteStatus (Draft/Issued/Applied/Voided) enums; CreditNote + CreditNoteLine entities
- CreditNoteService: CreateCreditNoteAsync, ApplyToInvoiceAsync (links to invoice, reduces/increases payable), VoidCreditNoteAsync
- FIN-CALC-13 cap: credit notes against an invoice ≤ original invoice total (validated on apply)
- Debit notes increase payable, not capped by credit total
- Void is idempotent (voiding an already-voided note is a no-op)
- Branch isolation: credit note BranchId must match invoice BranchId; enforced by FinanceDbContext global filter + write enforcement
- Permission checks: finance.creditnote.create / apply / void
- Audit write per operation (create, apply, void)
- Ambient transaction per operation
- Migration `B2B3FinanceCreditNotes` (file-only) — CreditNote + CreditNoteLine tables in `finance` schema
- Registered in Host ServiceCollectionExtensions as scoped
- 24 unit + 6 integration tests passing on SQL Server

### FIN-010…014 (P1B) — Supplier payments
- SupplierPayment domain: SupplierPaymentStatus (Recorded/PartiallyAllocated/FullyAllocated/Reversed); SupplierPayment, SupplierPaymentAllocation, SupplierPaymentReversal entities
- SupplierPaymentService:
  - RecordPaymentAsync (FIN-010): date, method, reference, amount, RecordingBranchId; idempotency key prevents duplicates (IDEM-01..05); duplicate payment warning (FIN-013); payment cannot exceed outstanding unless excess kept as credit (FIN-012)
  - AllocatePaymentAsync (FIN-011): allocate across multiple invoices; partial payments; unallocated remainder stays on payment (FIN-048); cross-branch requires finance.payment.cross_branch (FIN-047); no cross-supplier allocation
  - ReversePaymentAsync (FIN-014): never delete; reversal entry with reason; restores invoice status
- FIN-CALC-14: allocation ≤ invoice open balance (total − payments − credits)
- FIN-CALC-15: Σ allocations ≤ payment amount
- FIN-CALC-16: supplier payment same caps on AP side
- Permission checks: finance.payment.record / allocate / cross_branch
- Branch isolation: RecordingBranchId enforced via FinanceDbContext global filter + write enforcement
- Audit write per operation (record, allocate, reverse)
- Ambient transaction per operation
- Migration `B2B4FinanceSupplierPayments` (file-only) — SupplierPayment, SupplierPaymentAllocation, SupplierPaymentReversal tables in `finance` schema
- Registered in Host ServiceCollectionExtensions as scoped
- 31 unit + 10 integration tests passing on SQL Server

## Blocked / Not Started

### FIN-007 (P1B) — Supplier credit/debit notes linked; reduce payable
- **Implemented** — see Completed section above.

### FIN-010…014 (P1B) — Supplier payments
- **Implemented** — see Completed section above.

### FIN-041 (P1A) — Credit exposure via ICreditExposureQuery / IReserveCredit / IReleaseCredit
- **Implemented (base path)** — `CustomerCreditExposure` + `CreditReservation` entities, `CreditExposureService` (MOD-11/12/13/14/15): atomic check-and-set reserve/release, fail-closed (TD-3), idempotency (IDEM-01…05), Version concurrency token, typed rejection (OverLimit/Overdue/Blocked). `ICustomerQuery` contract + `CustomerQuery` provider (Finance reads credit limit via contract, MOD-4). Migration `B2B6FinanceCreditExposure` (file-only). 9 unit + 6 integration tests. The override path (SAL-061/OD-05/ADR-019) remains blocked and is not implemented; invoice/payment component updates (MOD-15/17) land with A3/B1 invoice processing.

### FIN-045…052 (P1B) — Cross-branch payments
- **Implemented (AP side, TD-8 default)** — `SupplierPaymentService` enforces the full cross-branch rule set: FIN-046 `RecordingBranchId` stored immutably; FIN-047 every allocation requires `finance.payment.allocate` + recording-branch scope, same-branch also invoice-owning-branch access, cross-branch additionally `finance.payment.cross_branch` (access to both branches alone insufficient); FIN-048 unallocated balance on the payment; FIN-049 404 (`BranchNotFoundException`) for out-of-scope invoices / 403 for visible-but-unauthorized; FIN-052 AP mirror. The AR/customer-payment side (FIN-045…049 primary) — `CustomerPaymentService` records/reverses payments (FIN-030 core, 2026-12-04) and, since FIN-020 INC4 (`ae60f02`, 2026-12-15), allocates to `CustomerInvoice` (`AllocateAsync`: FIN-CALC-14/15, FIN-047 cross-branch, exposure decrement; HTTP blocked by B-12).
- **Independent-review remediation (2026-12-04)** — four findings fixed and verified: (P1) authorization (payment recording-branch access, `finance.payment.allocate`, per-invoice branch + cross-branch permission) is now validated BEFORE the idempotency replay, so an `AlreadyCompleted` replay can never leak allocations to an unauthorized caller; (P2) a per-invoice `UPDLOCK+ROWLOCK` (stable sorted order) serializes every open-balance change across allocation, reversal, and credit-note apply/void, and the invoice `RowVersion` is advanced on EVERY allocation as an optimistic backstop — closes the PartiallyPaid over-allocation race; (P3) IDEM-02 key scoped by operation+user+payment, IDEM-03 exact original result persisted/replayed via the response snapshot, IDEM-05 concurrent same-key waits and replays (`TryClaimOrReplayAsync`), and a begin-transaction failure releases the claim (no stuck InProgress); (P4) audit assertions check actor/branch/non-null correlation id, an explicit `DbUpdateConcurrencyException`-translation test, and deterministic real-SQL-Server concurrency tests (partially-paid invoice, two payments, exactly one wins, never over-allocated). 8 unit + 3 integration tests. Full suite 976/976.

### INB-042 (P1A) — Finance consumption of SupplierReturnPosted
- **SupplierReturnExpectationService** + **SupplierReturnPostedConsumer**: Finance now consumes `SupplierReturnPosted` (published by Inbound on supplier-return ship) and records exactly one `SupplierReturnExpectation` per return (idempotent, audited, branch-safe, transactional). Migration `B2B5FinanceSupplierReturnExpectation` (file-only). 11 tests. The notification/consumption contract is complete; auto-creating a `CreditNote` is a non-blocking owner brief (`docs/OWNER-DECISIONS-REVIEW.md` §6) — manual FIN-007 is the default.

## Verification
- Build: 0 errors / 0 warnings (2026-12-03)
- Format: clean (`dotnet format --verify-no-changes` exit 0)
- ArchitectureTests: 22/22 passed
- Finance unit tests: 167/167 passed (135 + 5 INB-042 + 9 FIN-041 + 18 FIN-030/045…052)
- Finance integration tests: 71/71 passed (51 + 4 INB-042 + 6 FIN-041 + 9 FIN-030/045…052 + 1 NFR-011 no-double-invoice, on SQL Server throwaway DBs)
- Full suite (2026-12-05): 977/977 passed (479 unit + 498 integration; 15 projects incl. Sales 12+7, IDEM-06 retention 8)
- No migrations applied to shared dev DB — all file-only
- No commits, pushes, or deployments

## NFR-011 no-double-invoice (2026-12-05, hardened 2026-12-06)
`NFR_011_Integration_ConcurrentCreateFromDispatch_NoDoubleInvoice` — deterministic gate (no timing): tx1 inserts inside an open transaction holding the FIN-028 unique `DispatchId` key (`await t1` gates); t2 attempts the same key and is asserted blocked; committing tx1 makes t2 fail with 2627 (`DbUpdateException`); exactly one row remains. `try/finally` disposes on failure. Full suite 977/977; build 0/0; format clean. Matrix rows PLT-071/FIN-005/FIN-029a/NFR-011 reconciled to Complete in `docs/OWNER-DECISIONS-REVIEW.md`.

## Next Executable
FIN-030 (Customer payments, AR side of FIN-045…049) — record/reverse core (2026-12-04) + allocation leg complete at service level (FIN-020 INC4 `ae60f02`, 2026-12-15); HTTP blocked by B-12. FIN-025 (AR credit notes) complete at service level (INC1 schema + INC2 `CustomerCreditNoteService`, 2026-12-15; Option A + Paid-flip amendment per Register). AP side (FIN-052) complete.
FIN-006 remains blocked (ADR-007 not accepted). FIN-041 override path (SAL-061) remains blocked (OD-05/ADR-019).
