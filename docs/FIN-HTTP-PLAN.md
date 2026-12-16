# FIN-HTTP-PLAN — Finance AR HTTP layer (B-12 Option B)

Date: 2026-12-15. Authority: owner message 2026-12-15 (B-12 Option B lifted for
this slice only; Register 2026-12-15). Branch `fix/d14-inert-by-default`.

## Inventory (existing service surface, no business logic changes)

| Service | Methods | Permission (service-enforced) |
|---|---|---|
| `CustomerPaymentService` | `RecordPaymentAsync(customerId, recordingBranchId, paymentDate, method, reference, amount, idempotencyKey)` FIN-030/013 | `finance.payment.record` |
| | `AllocateAsync(paymentId, allocations, idempotencyKey)` FIN-020 INC4, FIN-045…049 | `finance.payment.allocate` (+`finance.payment.cross_branch` foreign branch) |
| | `ReversePaymentAsync(paymentId, reversalReason, reversedBy)` FIN-030 (AR reversal; PRD FIN-014 AP-side) | `finance.payment.record` |
| `CustomerCreditNoteService` | `CreateCreditNoteAsync(invoiceId, noteNumber, amount, reason, noteDate?, key?)` FIN-025 | `finance.creditnote.create` |
| | `ApplyCreditNoteAsync(noteId, key?)` FIN-025, FIN-CALC-13 | `finance.creditnote.apply` |
| | `VoidCreditNoteAsync(noteId, reason?)` FIN-025 (void-after-Paid blocked) | `finance.creditnote.void` |
| `CustomerInvoice` reads | **none exist** — new `CustomerInvoiceQueryService` (Finance.Infrastructure, own tables only, MOD-1/5) | new read code (below) |
| `CustomerCreditNote` reads | **none exist** — new `CustomerCreditNoteQueryService` (INC3) | new read code (below) |

Conventions mirrored from Shipping (SHIP-1 INC3, `ShippingEndpoints.cs` +
`ShippingSeed` + `HttpAuthMatrixTests` rows + `NotificationDeliveryHttpTests`
host-process pattern): minimal APIs in Host `Endpoints/`, thin mapping only;
`Guard` error mapping (branch-not-found 404 BRN-012, branch-denied 403
BRN-013, `ArgumentException` 400, rule `InvalidOperationException` 409);
`Idempotency-Key` header mandatory on POSTs (missing → 400 `missing_idempotency_key`);
`perm:*` policies via `SupplyForgeAuthorization.PermissionPolicyPrefix`;
CompanyAdministrator-only seed (TD-11 pattern, B-12 Option B).

## Decisions (recorded in Decision Register at INC1)

1. **New read permission codes** (unavoidable — no invoice/payment/credit-note
   read code exists): `finance.customerinvoice.read`,
   `finance.customerpayment.read` (none needed — no payment read endpoints in
   this slice; only invoice + credit-note reads), `finance.customercreditnote.read`.
   Added to `PermissionCodes`, seeded CompanyAdministrator-only by new Host
   `FinanceArSeed` (also creates catalogue rows + grants for the existing
   payment/creditnote codes, which `PlatformCatalogueSeed` does not seed).
2. Reverse-payment `reversedBy` = authenticated caller identity (JWT `sub`/name).
3. Invoice list filters: `customerId`, `status`, `branchId` (branch additionally
   constrained by BRN-010 query filter; foreign branch → empty list, single-get
   foreign → 404 per BRN-012). Credit-note list: `customerInvoiceId`, `customerId`, `status`.
4. No new migrations. No Finance HTTP tests project: tests go to
   `tests/PlatformCore.IntegrationTests/FinanceArHttpTests.cs` (real-Host
   pattern, `TestUsers`/`TestPermissionGrant`) + auth-matrix rows; that project
   gains a `Finance.Infrastructure` reference for seeding AR rows.

## Endpoints (`/api/v1/finance`, all CompanyAdministrator-only via perm policies)

INC1 — invoice reads (FIN-020/021/022, FIN-045, BRN-011…014):
- `GET /customer-invoices` (list; filters above) — `finance.customerinvoice.read`
- `GET /customer-invoices/{id}` (with lines, derived overdue) — same

INC2 — payments (FIN-030, FIN-013/014, FIN-045…049, FIN-CALC-14/15):
- `POST /customer-payments` (record; Idempotency-Key) — `finance.payment.record`
- `POST /customer-payments/{id}/allocations` (allocate; Idempotency-Key) — `finance.payment.allocate`
- `POST /customer-payments/{id}/reverse` (reason; Idempotency-Key) — `finance.payment.record`

INC3 — credit notes (FIN-025, FIN-CALC-13, FIN-023 path):
- `POST /customer-credit-notes` (create Draft; Idempotency-Key) — `finance.creditnote.create`
- `POST /customer-credit-notes/{id}/apply` (Idempotency-Key) — `finance.creditnote.apply`
- `POST /customer-credit-notes/{id}/void` (reason; Idempotency-Key) — `finance.creditnote.void`
- `GET /customer-credit-notes`, `GET /customer-credit-notes/{id}` — `finance.customercreditnote.read`

## Verification per increment

`dotnet build` 0 errors; `dotnet format --verify-no-changes` exit 0; targeted
Finance unit/integration + PlatformCore HTTP tests; ONE full
`DOCKER_CONTEXT=default scripts/test-all.sh` (background, log file); pass =
EXIT=0 + zero `Failed!`. Failure output saved to file before reading.

## Out of scope

Reporting/B3, ADR-017…019 dependents, permission widening beyond
CompanyAdministrator, dev-DB migration apply, merge to main.
