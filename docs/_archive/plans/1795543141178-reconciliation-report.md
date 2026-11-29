# SupplyForge — Project State Reconciliation (read-only audit)

Audit date: 2026-11-24. **Read-only.** No source, test, config, migration, or
doc was modified. No migration applied, no commit/push, no Part 2 / A1-5.

**Artifact note:** the first version of this report overwrote the A1-4
implementation plan at
`.kilo/plans/1795543141178-a1-4-warehouses-locations-plan.md`. That plan has
been **restored** at the same path; this report is preserved separately here.
The two artifacts are now distinct.

## 1. Verified state (personally checked)

Read-only commands: `git status`, `git log --oneline -10`, `git diff`,
`git diff --cached`, `git status --porcelain`, file reads, `grep`, snapshot and
migration inspection.

- Branch `main`, up to date with `origin/main`. **Nothing staged.**
- Last commit **`708d171` A1-3**. A1-4 is **not committed**.
- 7 modified files, 13 untracked paths (§3).
- `docs/HANDOFF.md` and root `HANDOFF.md` have the **same blob hash**
  (`4fee8cc → 9dfff24`) — identical.
- Migration `20261124181017_A1WarehousesLocations.cs` exists, is **untracked**,
  creates only `Warehouse` + `StorageLocation`; snapshot has both entities and
  `CK_StorageLocation_Type_Valid`.
- `MasterDataDbContext` has **no `HasQueryFilter`** and no `BranchScope` — Part
  2 **not started**.
- `ICurrentBranchScope` is still the partial single-`BranchId` interface; no
  `IsCompanyWide` column on `platform.User`.
- New tests: 7 unit + 12 integration = 19; baseline 230 + 19 = **249**.

**Not re-run (plan mode blocks mutating commands):** `dotnet build`,
`dotnet test`, `dotnet format`. Build 0/0, format clean, **249/249 twice** are
**owner-reported** (produced earlier by the code agent; transcript shows two
green runs 24+17+68+48+92). They match the verified file/test counts.

## 2. Completed work by increment

| Increment | State | Evidence |
|---|---|---|
| M0-0…M0-5, A0-1…A0-9 | Done, committed | `docs/A0-PROGRESS.md`; log |
| A1-1 | Done, committed (`704b665`) | `A1-PROGRESS` §5 |
| A1-2 | Done, committed (`704b665`) | §6 |
| A1-3 | Done, committed (**`708d171`**) | §7 |
| D0 / R0 / A0-8 / A0-9 | Done, committed | log |
| **A1-4 Part 1** | **Done, uncommitted, owner review pending** | §3 |
| A1-4 Part 2 | **Not started** | no filters, no flag |
| A1-5…A1-9 | Not started | — |

## 3. Uncommitted changes and purpose

Modified:
- `.../MasterData.Infrastructure/Data/MasterDataDbContext.cs` — DbSets + mappings, **no filters**.
- `.../Data/Migrations/MasterDataDbContextModelSnapshot.cs` — regenerated.
- `src/Host/.../ServiceCollectionExtensions.cs` — registers the guard port → placeholder.
- `tests/MasterData.IntegrationTests/PartnersAndSharedMasterTests.cs` — A1-3 migration test de-coupled to its own 7 tables by name (A1-4 owns the 15-table total); nothing removed.
- `docs/A1-PROGRESS.md` — new §1c.
- `docs/HANDOFF.md`, `HANDOFF.md` — one added A1-4 sentence.

Untracked:
- `.../MasterData.Domain/{Warehouse,StorageLocation,LocationType}.cs`
- `.../MasterData.Contracts/Location/ILocationDeactivationGuard.cs`
- `.../MasterData.Infrastructure/Location/DefaultLocationDeactivationGuard.cs`
- `.../Data/Migrations/20261124181017_A1WarehousesLocations.cs` (+ `.Designer.cs`)
- `.../PlatformCore.Contracts/Security/ICurrentBranchScope.cs` (**partial, Part 2 only**)
- `tests/MasterData.UnitTests/StorageLocationTests.cs`
- `tests/MasterData.IntegrationTests/WarehouseLocationTests.cs`
- `.kilo/`

## 4. Conflicting or obsolete instructions

1. **Two A1-4 plans.** `1795541990951-a1-4-warehouses-locations.md` (19:46,
   earlier agent) is **superseded** (uses `Location`, per-branch code,
   constructor-injected scope, BRN-013/014 HTTP tests). It is **not marked
   superseded** — risk of a future agent following it.
2. **HANDOFF pending line is self-contradictory:** "A1-4 Part 1 done" then
   "then **A1-4 next**".
3. **`A1-PROGRESS` §1 table** still says A1-4 **"Planned"**; §1c says done.
4. **Decision Register has no A1-4 entry** (Q-A…Q-E, removed check).
5. **Root `AGENTS.md` has no single-writer / handoff rule.**
6. **Earlier partial A1-4 source was in a stray non-project folder**
   `SupplyForge.MasterData.Domain/`; moved into
   `SupplyForge.MasterData/Domain/` and completed. Empty stray dir remains.
7. (Pre-existing) HANDOFF §4 expects ADR-001…016; only 001–006, 008, 009 exist.

## 5. Accepted owner decisions (newest win)

- **Q-A** `Warehouse.Code` unique company-wide, **non-filtered**.
- **Q-B** entity/table **`StorageLocation`**.
- **Q-C** `IsCompanyWide` on `platform.User` in **Part 2**, migration **file only**; BRN-010: "Users assigned one+ branches or company-wide scope flag."
- **Q-D** `ICurrentBranchScope` = `BranchIds` + `IsCompanyWide` + `CanAccess(Guid)`.
- **D1** one scoping mechanism; every future stock table carries `WarehouseId`.
- **D2** MasterData owns `ILocationDeactivationGuard`; Inventory implements in A1-5; A1-4 placeholder allows all.
- **D3** `datetimeoffset` from `TimeProvider`, no SQL default.
- **D4** no delete; `Restrict` only for parents with children; cross-module ids plain `Guid`, no FK.
- **D6** scope not via `AmbientDbSession`; filter reads a DbContext property.
- **Removed** `CK_StorageLocation_IsBlocked_Implies_Inactive` (no PRD basis).
- **Part 1 complete; no commit/push authorized; Part 2 not started.**

## 6. Outstanding owner decisions

- **Q-E (open, do not assume):** null branch scope must **fail closed for
  normal requests**; **seed and migration operations must retain the required
  system-level data access**. No solution chosen yet.
- **Part 1 review/approval.**
- **Commit/push of Part 1:** **prohibited** unless separately authorized in
  writing. Approval of Part 1 does **not** authorize commit or push.
- Older, unrelated: ADR-007, ADR-011, OD-03/TD-5, PLT-013, Q-5, Q7/MD-003.

## 7. Documentation inconsistencies

- HANDOFF pending-line contradiction (§4.2).
- HANDOFF §2 status table not updated for A1-4.
- `A1-PROGRESS` §1 A1-4 row still "Planned".
- Decision Register missing A1-4 decisions.
- Old plan not marked superseded.
- Root `AGENTS.md` missing handoff protocol.
- (Pre-existing) ADR folder incomplete vs HANDOFF §4.

## 8. Exact next step

1. **Owner reviews Part 1** (this report + working tree).
2. **Do not commit or push Part 1** unless separately authorized in writing.
3. Only after explicit authorization: resolve **Q-E**, then **Part 2**
   (branch scope) — `platform.User.IsCompanyWide` (migration file only),
   `ICurrentBranchScope`, DbContext filters, write guard, DbContext tests,
   MOD-10 architecture test. **Do not commit Part 2 until reviewed.**
4. Do **not** start A1-5.

## 9. Proposed doc-sync edits (do not apply until approved)

`docs/A1-PROGRESS.md`
- §1 table: A1-4 → **"Part 1 done 2026-11-24 (uncommitted); Part 2 pending"**.
- §1c evidence: files, migration name, 19 tests, 249/249 ×2 (owner-reported),
  format clean, **not committed/pushed**.

`docs/HANDOFF.md` + `HANDOFF.md` (identical)
- Replace the contradictory pending sentence with: A1-4 Part 1 done, awaiting
  review; **no commit/push**; next = review → Part 2 after Q-E.
- Update §2 status row for A1-4.

`docs/Decision Register.md`
- Add A1-4: Q-A…Q-E, D1–D6, removed check, Part 1 status.

`.kilo/plans/1795541990951-a1-4-warehouses-locations.md`
- Add header: **"SUPERSEDED — do not follow."**

## 10. Proposed shared agent handoff protocol (minimum changes)

**Root `AGENTS.md`** — add "Shared state and handoff":
1. **One writer at a time**; owner assigns the active agent.
2. **Read first:** latest `docs/HANDOFF.md` + `docs/A1-PROGRESS.md` + current plan. Do not trust chat summaries.
3. **Record before stopping:** completed work, owner decisions, verification commands + results, remaining tasks, commit/push status.
4. **Superseded plans:** mark old plan files `SUPERSEDED` and link the new one.
5. **No commit, push, or migration apply** without explicit owner approval; Part 1 stays uncommitted even after review unless separately authorized.
6. **Verify, don't assume:** re-read files another agent claims to have changed.

**`HANDOFF.md` / `docs/HANDOFF.md`** — add a 4-line "Current handoff" block at
the top of §2: active agent, last commit, uncommitted scope, next step, "read
before any edit". Keep copies byte-identical.

**`docs/A1-PROGRESS.md`** — add "Last updated by / active agent" header; every
increment ends with status, files, tests, owner decisions, commit status.

**No new documentation files. No PRD duplication.**

## 11. Audit limitations

- Build/test/format **not re-run** (plan-mode restriction); owner-reported.
- Dev DB not inspected; "migration never applied" is owner-reported, consistent
  with the untracked migration and no `database update` in the transcript.
- Authorship of the earlier partial A1-4 attempt inferred from timestamps/content
  (never committed).

**Stop. Wait for explicit owner approval. Do not modify anything.**