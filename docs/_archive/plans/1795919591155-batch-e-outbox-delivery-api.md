# Batch E — Outbox Delivery Completion (read-only plan)

**Goal:** Complete the outbox delivery loop (P1A, OUT-01…07, MOD-TXN-01…03) by adding the dead-letter read API, the manual dead-letter retry API, authorization + audit for those administrative operations, verified with SQL Server integration tests. Defer the first production consumer to its owning module (owner decision D-E3 = C1).

**Status:** PROPOSED — awaits owner approval before any implementation. No files modified yet.

**Plan file:** `.kilo/plans/1795919591155-batch-e-outbox-delivery-api.md`

---

## 1. Owner decisions applied (D-E1…D-E5)

| Decision | Resolution |
|---|---|
| D-E1 Permission ownership | **Option A:** Outbox permissions are Integrations module codes, NOT PlatformCore shared catalogue. Codes: `integrations.outbox.read`, `integrations.outbox.retry`. Defined in `Integrations.Contracts` (`IntegrationsPermissionCodes`) — module-owned, stable, referenced by Host policies and Host-orchestrated seed. |
| D-E2 Role assignments | Both permissions granted **only to Company Administrator** (`company_administrator`). No Accountant or other role mapping. |
| D-E3 First consumer | **C1:** Defer. No production `IOutboxConsumer` in Batch E. Dispatcher remains a valid no-op with zero subscribers (OUT-07). |
| D-E4 Dead-letter query | **Option B:** Integrations query contract `IOutboxQuery` in `Integrations.Contracts`; EF Core impl `OutboxQuery` in `Integrations.Infrastructure` reading `IntegrationsDbContext`. Host endpoints must NOT query `IntegrationsDbContext` directly. Mirrors MasterData `ILocationQuery`/`LocationQuery` pattern — no separate `.Application` project. Limit-only (default 50, max 100); not called pagination. |
| D-E5 Permission seeding | **Host-orchestrated seed via existing composition-root pattern.** `IntegrationsPermissionCodes` (module-owned) lives in `Integrations.Contracts`; Host inserts Integrations codes + `CompanyAdministrator` → both mappings into `PlatformCoreDbContext.Permissions/Roles/RolePermissions` during its existing seed scope (`Program.cs` seed block, after `PlatformCatalogueSeed`). **No `Integrations.Infrastructure → PlatformCore.Infrastructure` project reference is assumed or added.** Codes remain module-owned; Host remains pure orchestrator. |

---

## 2. Production-correctness review findings (read-only, evidence-based)

### 2.1 Integrations permission seeding ownership — DECISION: Host-orchestrated seed

**Evidence:**
- `Integrations.Infrastructure.csproj` references only Integrations domain + contracts + Shared. It does **not** reference `PlatformCore.Infrastructure` and cannot reach `PlatformCoreDbContext`.
- `platform.Permission`/`Roles`/`RolePermissions` tables are owned by `PlatformCoreDbContext` (`src/Modules/PlatformCore/.../Data/PlatformCoreDbContext.cs:22-25`).
- `PermissionResolver` resolves codes against `PlatformCoreDbContext.Permissions/Roles/RolePermissions` (`.../Application/Auth/PermissionResolver.cs:32-37`) — unknown code → deny (PLT-022, fail closed).
- `PlatformCatalogueSeed` comment: module codes are "deliberately not pre-seeded" by PlatformCore; each module seeds its own codes + role mappings.
- Host (`Program.cs:62-82`) is the composition root that orchestrates `PlatformCatalogueSeed` + `MasterDataSeed` against their own DbContexts.

**Options compared:**
- **Module-owned seed in Integrations.Infrastructure:** requires `Integrations.Infrastructure → PlatformCore.Infrastructure` reference so `IntegrationsSeed` can write `platform.Permission`/`RolePermission`. Not assumed approved; adds cross-module coupling (Integrations writes Platform Core's shared catalogue). Rejected for Batch E.
- **Host-orchestrated seed (composition root):** `IntegrationsPermissionCodes` (module-owned constants) live in `Integrations.Contracts`; Host references `Integrations.Contracts` and inserts Integrations codes into `PlatformCoreDbContext` during the existing seed scope. No new project reference; Host already seeds PlatformCore tables via `PlatformCatalogueSeed`. Chosen.

**Trade-off / justification:** Host inserts Integrations-owned codes into Platform Core's shared catalogue table — a composition-root cross-cutting concern, consistent with Host already seeding PlatformCore tables. Codes themselves remain module-owned (defined in `Integrations.Contracts`, not PlatformCore shared catalogue). No new project reference, no cycle, no unnecessary abstractions (no `IPermissionWriter`). Authorization fails closed when a permission is absent (`PermissionResolver` deny default). This is the least architecturally disruptive option that preserves module ownership of the codes.

### 2.2 Retry + Audit failure handling — DECISION: retry first, audit only on success, not atomic

**Evidence:**
- `RetryDeadLetterAsync` (`OutboxDispatcher.cs:103-120`) is a single atomic conditional UPDATE on `IntegrationsDbContext` (`WHERE Id=@id AND Status='DeadLetter'`), NO surrounding transaction, returns `affected > 0`.
- `IAuditWriter.WriteAsync` (`PlatformSharedServices.cs:32-58`) writes to `PlatformCoreDbContext.AuditLogs` via `_db.SaveChangesAsync` — a **different DbContext/context** than the outbox retry. `PlatformSharedServices.WriteAsync` already applies `SensitiveDataRedactor.RedactDetails(detailsJson)` (PLT-044 choke point) — reuse this; do not build a new redaction framework.

**Accepted trade-off (documented, not atomic):**
The retry is the durable operation. Audit is attempted only after a successful retry. Audit failure must be logged explicitly with sufficient non-sensitive identifying context (messageId, eventType). Audit failure must not undo the retry or change the successful HTTP response (still 200). Retry and audit are explicitly NOT atomic — a small audit-gap window (retry durable, audit lost) is accepted and logged, which is the safest practical outcome without distributed transactions. Reuse existing logging (`ILogger`) and audit (`IAuditWriter`, `SensitiveDataRedactor`) infrastructure; no new abstractions.

**Inconsistency scenarios (documented, accepted):**
1. Retry succeeds (`Status` → `Pending`, durable) → audit write fails → missing audit record for a real status change. **Not reported as failure; retry is not undone; audit failure logged.**
2. Audit write succeeds → retry returns `false` (row was not DeadLetter, e.g. already retried by a concurrent caller) → avoided by **only auditing when retry returns `true`** (no false audit entry).
3. Two concurrent retries: conditional UPDATE lets only one winner affect the row → loser gets `affected=0` → 404, no audit. (Covered by concurrent-retry test.)

**Recommended safest practical solution (no distributed txn, no Outbox redesign):**
1. Call `RetryDeadLetterAsync(id)` FIRST — this is the durable state change (single atomic UPDATE).
2. Branch on returned bool:
   - `true` (winner, row requeued): write audit entry via `IAuditWriter` (actor, action `outbox.retry`, entity `OutboxMessage`, entityId=messageId, branchId=message's BranchId, redacted `detailsJson` containing messageId+eventType+old→new status transition — **no PayloadJson, no LastError**). If audit write fails, **log the error explicitly with identifying context (messageId, eventType) using `ILogger`**, do **not** report the retry as failed, do **not** undo the durable retry, do **not** produce a false audit entry. Continue returning 200.
   - `false` (loser or row not DeadLetter): return 404, **no audit**.
3. Return 200 `{id, status}` on winner; 404 otherwise.

**Existing conventions reused:** `IAuditWriter` (Shared), `SensitiveDataRedactor.RedactDetails`, `ILogger` logging, `Results.Problem` error shape, `PrincipalSubject.TryGetUserId` for actor.

### 2.3 Concurrent manual retry — deterministic test design

**Evidence:** `RetryDeadLetterAsync` uses `UPDATE ... SET Status='Pending' ... WHERE Id=@id AND Status='DeadLetter'`. SQL Server row-level locking guarantees exactly one caller affects the row. Winner: `affected=1` → true → 200. Loser: `affected=0` → false → 404. No uncontrolled state transitions; transition from DeadLetter is conditional.

**Deterministic test strategy (no arbitrary Task.Delay timing; `Task.WhenAll` alone is not assumed to guarantee concurrent execution):**
- Seed one DeadLetter outbox row via `IntegrationsDbContext`.
- Create two `OutboxDispatcher` instances, each with its own `IntegrationsDbContext`/connection (each caller gets its own connection, race runs across connections).
- Create a `System.Threading.Barrier(2)`.
- Launch both retries concurrently via `Task.WhenAll`: each task (a) opens its connection if not already open, (b) signals `barrier.SignalAndWait()` so both connections are ready before either executes the UPDATE, (c) calls `RetryDeadLetterAsync(id)`, returns the bool.
- Assert exactly one returned `true` (200) and the other returned `false` (404).
- Re-read the row via a fresh `IntegrationsDbContext` and assert `Status == 'Pending'` exactly once (not re-queued twice).
- Verify exactly one audit entry exists for that `messageId` (only the winner audited; the loser returned 404 before audit).
- Clean up the row and its audit entry.

This is deterministic because SQL Server serializes the conditional UPDATE at the row level regardless of scheduling timing, and the barrier guarantees both callers are poised to execute before either does.

### 2.4 Dead-letter query — DECISION: limit-only, bounded, deterministic ordering

**Evidence:** `OutboxMessage` columns include `PayloadJson` and `LastError` (free-form exception messages that may contain secrets/PII/connection strings).

**Recommendations:**
- `IOutboxQuery.GetDeadLetterAsync(int limit, CancellationToken)` with `limit` **default 50, strictly capped at 100** (values above 100 clamped — not pagination, just a bound).
- Deterministic ordering: `ORDER BY OccurredAt DESC, Id ASC` (Id as secondary tiebreaker).
- DTO projects ONLY: `id, eventType, version, occurredAt, correlationId, causationId, branchId, attemptCount, status, nextAttemptAt`. **Exclude `PayloadJson` and `LastError`** — `LastError` may contain sensitive data; excluding it avoids building a redaction framework for the read API. If an admin needs the error, that's a separate diagnostic concern (out of scope).
- Read endpoint returns 200 + (possibly empty) list — not 404 when no dead letters (list semantics).

### 2.5 Additional concerns

| Concern | Finding | Action |
|---|---|---|
| PLT-040 audit scope | PLT-040 lists create/update/void/status/permission/sign-in — a manual retry **is a status change** → audit the retry. Read is **not** listed → do not audit the read API (owner clarification honored). | Audit retry only (winner only, per §2.2). |
| PLT-044 redaction | `SensitiveDataRedactor.RedactDetails` already exists as shared choke point. | Pass only non-sensitive fields in `detailsJson` (messageId, eventType, old→new status); never PayloadJson/LastError. |
| PLT-022 endpoint coverage | Every Host endpoint must declare `perm:*`, create-user, or `AllowAnonymous` (`EndpointAuthorizationCoverageTests`). | New endpoints declare `perm:integrations.outbox.read` / `.retry`. |
| BRN-011…014 | 404 not-exist / 403 in-scope-wrong-fn / 401 unauth. | Retry: 404 when row not DeadLetter; 403 when caller lacks permission; 401 unauth (auth middleware). Read: 200 empty list when none. |
| Branch scope | D-E2 grants both codes only to Company Administrator (company-wide scope). | No `BranchId` filter on read/retry for Batch E. Flag: if a branch-scoped role is later granted, add `BranchId` filtering. |
| No new migration | Batch E writes seed data only (Permissions/Roles/RolePermissions rows), no schema change. | Preserve all existing migrations; D.1/D.2 migrations remain file-only, not applied to dev DB. |
| Architecture boundary | Host endpoints must NOT query `IntegrationsDbContext` directly (D-E4 Option B). | Use `IOutboxQuery` contract + `OutboxQuery` impl in Integrations.Infrastructure. |

---

## 3. Requirement-to-implementation traceability table

| Req | Prio | Batch | Implementation | Verification |
|---|---|---|---|---|
| OUT-03 | P1A | E1, E2 | Dead-letter query + manual retry endpoint (existing `RetryDeadLetterAsync`) | `OUT_03_...` tests; 16/16 outbox green |
| PLT-071 | P1A | E1 | Dead-letter status queryable, bounded + deterministic | Dead-letter read API test |
| PLT-040 | P1A | E2 | Retry audited (user/time/entity/correlation/source); read not audited | Audit assertion in retry test |
| PLT-044 | P1A | E2 | `detailsJson` via `SensitiveDataRedactor`; no PayloadJson/LastError | Audit details assertion |
| PLT-022 | P1A | E1, E2 | Endpoints declare `perm:*` | `EndpointAuthorizationCoverageTests` green |
| BRN-011…014 | P1A | E1, E2 | 404 not-dead-letter / 403 insufficient permission / 401 unauth | Status-code assertions |
| OUT-04 | P1A | E1 | Response excludes `PayloadJson` (and `LastError`); metadata fields present | Response-shape assertions |
| D-E2 | — | E1, E2 | Only `company_administrator` holds both codes | 403 for non-admin role |

---

## 4. Ordered implementation batches (after approval)

### Batch E1 — Dead-letter read API
New/changed files:
- `src/Host/SupplyForge.Host/Api/ApiRoutes.cs` — add `ApiRoutes.Outbox.DeadLetter = V1 + "/integrations/outbox/dead-letter"`.
- `src/Modules/Integrations/SupplyForge.Integrations.Contracts/Outbox/IOutboxQuery.cs` — contract `Task<IReadOnlyList<OutboxMessageDto>> GetDeadLetterAsync(int limit, CancellationToken)` + DTO record (exclude `PayloadJson` and `LastError`).
- `src/Modules/Integrations/SupplyForge.Integrations.Infrastructure/Outbox/OutboxQuery.cs` — EF Core impl reading `IntegrationsDbContext.OutboxMessages` where `Status='DeadLetter'`, ordered `OccurredAt DESC, Id ASC`, `limit` default 50 capped at 100.
- `src/Host/SupplyForge.Host/Endpoints/OutboxEndpoints.cs` — new `MapOutboxEndpoints(IEndpointRouteBuilder)`: GET `DeadLetter`, `perm:integrations.outbox.read`, returns DTO list.
- `src/Host/SupplyForge.Host/ServiceCollectionExtensions.cs` — `AddScoped<IOutboxQuery, OutboxQuery>()`.
- `src/Host/SupplyForge.Host/Program.cs` — `app.MapOutboxEndpoints()`.
- `tests/PlatformCore.IntegrationTests/OutboxEndpointsTests.cs` — dead-letter row visible; pending row excluded; bound (default 50, max 100); deterministic ordering; 403 without permission; response excludes `PayloadJson`/`LastError`.

### Batch E2 — Manual dead-letter retry API + audit
New/changed files:
- `src/Host/SupplyForge.Host/Api/ApiRoutes.cs` — add `ApiRoutes.Outbox.Retry = V1 + "/integrations/outbox/{id:guid}/retry"`.
- `src/Host/SupplyForge.Host/Endpoints/OutboxEndpoints.cs` — POST `Retry`, `perm:integrations.outbox.retry`: call `OutboxDispatcher.RetryDeadLetterAsync(id)` first; if `true`, write audit via `IAuditWriter` (redacted `detailsJson`); return 200 `{id,status}`. If audit write fails, log via `ILogger` with context (messageId, eventType) but still return 200; document retry+audit not atomic. If `false`, return 404, no audit.
- `src/Modules/Integrations/SupplyForge.Integrations.Contracts/Security/IntegrationsPermissionCodes.cs` — `public const string OutboxRead = "integrations.outbox.read"; OutboxRetry = "integrations.outbox.retry";`
- `src/Host/SupplyForge.Host/Authorization/SupplyForgeAuthorization.cs` — add `OutboxReadPolicy`/`OutboxRetryPolicy` (`perm:` + IntegrationsPermissionCodes).
- `src/Host/SupplyForge.Host/Integrations/IntegrationsSeed.cs` — seed the two codes + `CompanyAdministrator` → both mappings into `PlatformCoreDbContext.Permissions/Roles/RolePermissions` (idempotent get-or-insert, mirroring `PlatformCatalogueSeed`). Lives in Host (composition root); no `Integrations.Infrastructure → PlatformCore.Infrastructure` reference.
- `src/Host/SupplyForge.Host/ServiceCollectionExtensions.cs` — register `IntegrationsSeed` (scoped).
- `src/Host/SupplyForge.Host/Program.cs` — call `integrationsSeed.EnsureSeededAsync()` in seed scope after `PlatformCatalogueSeed` (Host remains pure orchestrator).
- `tests/PlatformCore.IntegrationTests/OutboxEndpointsTests.cs` — dead-letter→retry→Pending→dispatcher delivers; 404 for non-dead-letter id; 403 without permission; **concurrent retry via barrier-coordinated `Task.WhenAll` (two independent connections poised at barrier before either UPDATE): one 200 + one 404, row Pending exactly once, exactly one audit entry**; **audit failure after successful retry: retry still returns 200, audit failure logged, retry not undone**; **seed idempotency: running seed twice produces no duplicate permission or role-mapping rows**; retry twice → second 404.

### Batch E3 — (deferred, owner D-E3 = C1)
No production `IOutboxConsumer`. Dispatcher operational with zero subscribers. Consumer registration left to owning module (Reporting/Finance/Inbound) when built.

### Batch E4 — Failure-scenario regression (tests only, folded into E1–E2)
- 401/403/404 matrix for both endpoints.
- Idempotent replay: retry twice → second returns 404 (no longer DeadLetter).

---

## 6. Items needing owner confirmation (minimal)

1. **Branch scope on read/retry (§2.5):** No `BranchId` filter for Batch E (caller is company-wide Company Administrator per D-E2). Confirm, or specify filtering if a branch-scoped role is later granted.
2. **INT-006 integration log (§2.5):** Retry makes no external adapter call; `IntegrationLog` write not strictly required. Confirm whether to log retry attempts.

The Integrations → PlatformCore reference question is **resolved** (Host-orchestrated seed, no new reference) and is not an open item.

---

## 7. Validation (run after implementation)
- `dotnet build` — 0 errors.
- `dotnet format SupplyForge.slnx --verify-no-changes` — exit 0.
- `dotnet test tests/ArchitectureTests` — `EndpointAuthorizationCoverageTests` green (new endpoints declare permission).
- `dotnet test tests/PlatformCore.IntegrationTests` — outbox + endpoint tests green, full suite green.
- Confirm migration files unchanged (D.1/D.2 migrations not applied to dev DB).

**Plan file:** `.kilo/plans/1795919591155-batch-e-outbox-delivery-api.md` — awaits owner approval before implementation.
