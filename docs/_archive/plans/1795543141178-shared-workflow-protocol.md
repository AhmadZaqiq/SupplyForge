# Shared OpenCode + Kilo Workflow — plan (refining; not final)

Four corrections are folded in: A1-4 decisions in the Decision Register,
refresh-at-handoff HANDOFF values, multiple-agent attribution, baseline Git
comparison. **No file is modified by this plan.**

## 0. Rules for the implementation agent

- Allowed files **only**: `AGENTS.md`, `HANDOFF.md`, `docs/HANDOFF.md`,
  `docs/A1-PROGRESS.md`, `docs/Decision Register.md`.
- Do **not** modify source, tests, migrations, configuration, or any plan file.
- Do **not** commit, push, or apply migrations. Do not start Part 2 or A1-5.
- Keep both HANDOFF files byte-identical.

## 1. Exact changes

### 1.1 `AGENTS.md` — add one section

Insert between `## What this project is` and `## Stack`:

```markdown
## Shared workflow (OpenCode + Kilo)
- **One writer at a time.** The owner sets `Active agent:` in `docs/HANDOFF.md` §2. If it names another agent, stop.
- **No concurrent writes.** If the previous agent's inactivity cannot be verified (no handoff, stale handoff, or another agent may still be active), do not write. Wait for the owner to confirm the handoff.
- **Start of every session:** read `docs/HANDOFF.md` §2 "Current handoff", `docs/A1-PROGRESS.md`, `docs/Decision Register.md`; run `git status` and `git log --oneline -3`; verify the handoff against the repo.
- **Conflict rule:** if HANDOFF, Git, actual source, or the Decision Register disagree, stop and report the discrepancy. Never resolve it with assumptions.
- **Before stopping or switching:** refresh the full handoff record (files, decisions, build/test/format, migration status, git status, last commit), `docs/A1-PROGRESS.md`, and `docs/Decision Register.md`; set `Active agent: none`.
- **Owner decisions win.** `docs/Decision Register.md` overrides agent assumptions and old plans. Mark a superseded plan `SUPERSEDED` and link its replacement.
- **No commit, push, or migration apply** without separate explicit owner approval. Never redo verified work without checking the handoff and the repo first.
```

### 1.2 `HANDOFF.md` and `docs/HANDOFF.md` — add one block (identical in both)

Insert immediately after the `## 2. Status` heading, before the table.
**Placeholders only** — the handing agent refreshes every value and the
timestamp; stale counts are never left in place:

```markdown
### Current handoff (refresh at every handoff; read before any edit)
- Last refreshed: <ISO-8601 timestamp, set by the handing agent>
- Active agent: none
- Last commit: <hash + subject, from git log -1>
- Git status: <counts from git status --porcelain at handoff; 0 staged unless stated>
- Uncommitted scope: <one line>
- Changed/new/deleted files: <summary or "see git status at handoff"; deleted: <none/list>>
- Decisions: <accepted IDs + open IDs, link Decision Register §8/§9>
- Build: <result> — <owner-reported | independently verified by <agent>>
- Test: <result> — <owner-reported | independently verified by <agent>>
- Format: <result> — <owner-reported | independently verified by <agent>>
- Migration: <name> created, <applied | NOT applied>
- Next step: <one line>
```

### 1.3 `docs/A1-PROGRESS.md` — add a header line and a log

After the `Authority:` line (currently line 5), add:

```markdown
**Active agent:** none · **Last handoff:** <ISO-8601 timestamp, refreshed at handoff>
```

Append at the end:

```markdown
## Handoff log

| Date | Agent | Increment | Files (changed/new/deleted) | Decisions | Build / Test / Format | Migration | Git status | Commit/push |
|---|---|---|---|---|---|---|---|---|
| <date> | OpenCode + Kilo (multiple agents) | <increment> | <changed/new/deleted> | <accepted/open IDs> | <results + owner-reported/verified> | <created/applied + name> | <counts at handoff> | <none / approved> |
```

### 1.4 `docs/Decision Register.md` — add two sections

Append after §7:

```markdown
## 8. A1-4 owner decisions (2026-11-24)

### Accepted

| ID | Decision |
|---|---|
| Q-A | `Warehouse.Code` unique company-wide, **non-filtered**. |
| Q-B | Entity/table name **`StorageLocation`** (DM-9.2). |
| Q-C | `IsCompanyWide` on `platform.User` in **Part 2**, migration **file only**. BRN-010: "Users assigned one+ branches or company-wide scope flag." |
| Q-D | `ICurrentBranchScope` = `BranchIds` + `IsCompanyWide` + `CanAccess(Guid)`. |
| D1 | **One** branch-scoping mechanism; every future stock table carries `WarehouseId` directly. |
| D2 | MasterData owns `ILocationDeactivationGuard` in `MasterData.Contracts`; Inventory implements it in **A1-5**; A1-4 ships a public placeholder that allows everything. |
| D3 | `CreatedAt`/`UpdatedAt` are `datetimeoffset`, set from `TimeProvider`, **no SQL default**. |
| D4 | **No delete operation**; `Restrict` only blocks deleting a parent with children; cross-module references are plain `Guid` with **no FK** (DM-4). |
| D5 | `Warehouse.Code` unique company-wide, non-filtered. |
| D6 | Branch scope must **not** use `AmbientDbSession`; `ICurrentBranchScope` on the Platform Core side; EF global filter reads a **DbContext property**; out-of-scope create rejected; company-wide sees all; a user with no branches sees nothing. **Part 2 only.** |
| — | **Removed** `CK_StorageLocation_IsBlocked_Implies_Inactive`: not PRD-required; a blocked Storage location can stay active. |

### Open

| ID | Requirement |
|---|---|
| Q-E | Null branch scope must **fail closed for normal requests**; **seed and migration operations must retain the required system-level data access**. No resolution chosen. |

## 9. Workflow authority

- Owner decisions recorded here override agent assumptions and old plans.
- A superseded plan must be marked `SUPERSEDED` with a link to its replacement.
- No commit, push, or migration application without separate explicit owner approval.
- If HANDOFF, Git, actual source, or this register disagree, stop and report; never resolve with assumptions.
- If the previous agent's inactivity cannot be verified, do not write until the owner confirms the handoff.
```

## 2. Implementation order and Git validation

1. **Capture baseline:** `git status --porcelain` (expected 7 modified + 13 untracked, 0 staged).
2. Apply **only** §1.1–§1.4 to the five allowed files.
3. **Prove scope:** `git status --porcelain` again; diff against baseline. Only the five authorized files may be additional; all pre-existing A1-4 changes remain.
4. `cmp HANDOFF.md docs/HANDOFF.md` → identical.
5. Show the complete `git diff` for the five files.
6. Do not commit, push, or apply migrations.

## 3. Fresh session start

1. Read the handoff block, `docs/A1-PROGRESS.md`, `docs/Decision Register.md`.
2. Run `git status` and `git log --oneline -3`.
3. Confirm `Active agent:` is you; otherwise stop.
4. Verify handoff vs repo; on any disagreement stop and report.
5. If previous inactivity cannot be verified, do not write; wait for owner confirmation.
6. Only then read the current plan and start.

## 4. Usage-limit handoff

1. Stop at a consistent point (green, or red with failing test names).
2. **Refresh** every handoff placeholder (files, decisions, build/test/format with owner-reported vs verified, migration status, git status, last commit, timestamp).
3. Update `docs/A1-PROGRESS.md` log and `docs/Decision Register.md` if decisions changed.
4. Set `Active agent: none`.
5. No commit, push, or migration.
6. Next session repeats §3.

## 5. Open item (needs owner decision)

The earlier plan `.kilo/plans/1795541990951-a1-4-warehouses-locations.md` is
superseded, but the allowed-file list forbids editing plan files. It therefore
stays unmarked. **Question:** should the implementation agent add a one-line
`SUPERSEDED` header to that old plan (expanding the allowed list by one plan
file), or leave it unmarked and record the supersession only in the handoff?
Recommendation: **leave it unmarked** (do not expand the allowed list); record
"old A1-4 plan superseded" in the handoff.

## 6. Non-goals

No new files, no PRD duplication, no architecture changes, no commit/push/
migration, no Part 2 or A1-5. The owner must set `Active agent`; agents cannot
enforce it technically.

**Plan remains open pending §5.**