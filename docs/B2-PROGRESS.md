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
- **BLOCKED** — contracts exist in Finance.Contracts, but implementation needs CustomerCreditExposure entity, CreditReservation store, credit limit config, and Sales event integration (SalesOrderConfirmed/Cancelled). Depends on CustomerInvoice domain (A3/Sales, not built).

### FIN-045…052 (P1B) — Cross-branch payments
- **Not started** — payment domain now built; cross-branch allocation rules (FIN-047, FIN-049, FIN-052) are enforced within SupplierPaymentService. Next executable: formalize cross-branch payment workflows.

## Verification
- Build: 0 errors / 0 warnings
- Format: clean (`dotnet format --verify-no-changes` exit 0)
- ArchitectureTests: 22/22 passed
- Finance unit tests: 135/135 passed
- Finance integration tests: 51/51 passed (on SQL Server throwaway DBs)
- No migrations applied to shared dev DB — all file-only
- No commits, pushes, or deployments

## Next Executable
FIN-045…052 (Cross-branch payments) — depends on payment domain (now built); next executable.
FIN-006 remains blocked (ADR-007 not accepted). FIN-041 remains blocked (needs CustomerInvoice domain).
