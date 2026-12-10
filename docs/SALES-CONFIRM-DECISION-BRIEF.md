# Sales Confirmation — Decision Brief (SAL-041 / SAL-061 / backorder ownership)

Status (2026-12-10): **superseded in part by SAL-RESERVE-1** — D-14 was accepted (D14-ACCEPT-1) and SAL-041/042/044 are implemented with `Inventory:Reservation:Enabled` ON by default (see `docs/A3-PROGRESS.md`). SAL-061 (OD-05/ADR-019) remains blocked. The text below is the historical pre-implementation record.

Status: **DRAFT — not a decision.** This brief records the parts of Sales Confirmation
that are fully implemented and the parts that remain blocked on owner decisions. Nothing
here is Accepted or Complete.

## What is implemented (unblocked, PRD-specified)

`SalesOrderService.ConfirmAsync` / `CancelAsync` (Sales module), on the real ambient
transaction (Sales + Finance + Platform Core + Master Data enlisted, MOD-TXN-01):

| Requirement | Behaviour | Status |
|---|---|---|
| SAL-031 | Draft → Confirmed → Cancelled status transitions | Implemented (draft) |
| SAL-032 | Confirm requires valid lines, an address, an Active customer | Implemented (draft) |
| SAL-060 | Atomic credit reservation at commit via `IReserveCredit` (MOD-12); a decline blocks | Implemented (draft) |
| SAL-024 | `ConfirmedAt` set once at confirm, immutable; prices already frozen at draft | Implemented (draft) |
| SAL-052 (credit part) | Cancel with reason releases the credit reservation via `IReleaseCredit` (MOD-14) | Implemented (draft) |
| PLT-073a | Order number allocated on confirm (`IDocumentSequence`) | Implemented (draft) |

Supporting fix: the **ambient session is now reentrant** — a nested
`BeginAsync` (e.g. Finance credit called from within Sales confirm) joins the
caller's transaction instead of opening a second connection. Only the owner
commits/rolls back, so the credit reservation and the order update are atomic.

Tests: `tests/Sales.IntegrationTests/SalesConfirmIntegrationTests.cs` (11 tests, real
SQL Server): success, over-limit block, no-address reject, inactive-customer reject,
idempotent replay, concurrent same-key confirm (exactly one credit reservation,
IDEM-05), branch isolation, SEC-12 IDOR foreign-branch read/mutate denial,
ConfirmedAt immutability, cancel credit release, atomic rollback when a later step fails.

## What is blocked (do NOT implement without owner approval)

### 1. SAL-041 — stock reservation during confirmation (blocked on D-14)

SAL-041: "Confirm requests reservation; line → Reserved / Partially Reserved / Not
Reserved." This requires the Inventory reservation (INV-021 / D-14), which is an
**implemented-but-unapproved draft** (see `docs/D-14-RESERVATION-DECISION-BRIEF.md`
§14). Wiring `ConfirmAsync` to `IReservationCommand.ReserveAsync` would activate the
D-14 business workflow, which the owner has not approved.

- **Blocked on:** D-14 owner sign-off (§14 five items) + Decision Register acceptance.
- **Consequence of the current gap:** a confirmed order has a credit commitment but no
  stock reservation. This is PRD-valid for SAL-032 (which requires only credit), and
  "Not Reserved" is an allowed SAL-041 line outcome, but the shortfall is not yet
  persisted as a backorder (see §3).
- **Recommendation:** approve D-14 §14, then add a `ReserveAsync` call in `ConfirmAsync`
  (per line, FIFO) and map the result to Reserved / Partially Reserved / Not Reserved.

### 2. SAL-061 — authorized credit override (blocked on OD-05 / ADR-019)

SAL-061: an authorized credit override requires an approved Platform Core decision, a
reason, and an audit record, validated by the Finance credit-reservation contract.
Contract details are **NEEDS OWNER APPROVAL (OD-05)**; ADR-019 is a proposal.

- **Blocked on:** OD-05 owner decision + ADR-019 acceptance.
- **Current behaviour:** no override path exists; a declined credit reservation blocks
  confirmation (fail-closed, SAL-060). This is correct and safe.
- **Recommendation:** do not invent override rules. Await OD-05.

### 3. Backorder system-of-record (open question, does not block the foundation)

SAL-042: "Short line: wait backorder, ship partial, or cancel line." The Inventory
draft persists a `Backorder` (stock-allocation pending-demand) ledger so FIFO
(INV-022) can be honoured on stock increases. The **Sales-side** backorder (customer
order management) is a separate downstream concern.

- **Open question:** should Sales be the system of record for the customer-facing
  backorder (requiring a Sales query contract for Inventory to drain), or is
  Inventory's allocation ledger sufficient with Sales notified via result/outbox?
- **Recommendation:** decide when Sales Confirm + D-14 are both approved; until then
  no backorder is created by confirmation (no stock reservation is requested).

## Next best milestone

Owner D-14 §14 sign-off → wire SAL-041 stock reservation into `ConfirmAsync` (the
single remaining P1 gap in the confirmation flow). OD-05/ADR-019 (SAL-061 override)
can follow independently.