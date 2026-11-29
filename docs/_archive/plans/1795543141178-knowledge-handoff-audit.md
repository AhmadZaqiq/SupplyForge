# SupplyForge — Knowledge & Handoff Documentation Plan (final, review only)

Plan mode only. **No repository file is edited by this plan.** Existing plans
stay untouched. The old A1-4 plan is recorded as superseded in HANDOFF, never
edited.

## 1. Authorized file allowlist — exactly 7 physical files

1. `AGENTS.md`
2. `HANDOFF.md`
3. `docs/HANDOFF.md`
4. `docs/A1-PROGRESS.md`
5. `docs/Decision Register.md`
6. `README.md`
7. `docs/DATABASE-GUIDE.md`

No other file may be created, edited, renamed, or deleted. No new
documentation files. All existing plans are excluded.

## 2. Source authority (highest to lowest)

1. **Latest explicit owner decisions** — `docs/Decision Register.md` §8/§9 and
   owner instructions. Overrides everything.
2. **Accepted ADRs** — `ADR/ADR-001…006, 008, 009`; govern architecture unless
   explicitly superseded by a newer owner decision or ADR.
3. **PRD** — `docs/prd/` (start `INDEX.md`, `00-how-to-use.md`); governs
   product requirements.
4. **`docs/HANDOFF.md`** — current operational state and exact next action.
5. **`docs/A1-PROGRESS.md`** — increment progress and verification evidence.
6. **`docs/DATABASE-GUIDE.md`** — verified database structure.
7. **`README.md`** — project overview and developer runbook.
8. **`.kilo/plans/*`** — temporary execution instructions, **never** a source
   of truth.

Conflict rule: if two sources disagree, stop and report; the higher source
wins; never resolve with assumptions. **If the PRD and an accepted ADR conflict,
stop and report — do not blindly choose one.** Owner decisions override agent
assumptions; ADRs govern accepted architecture; the PRD governs product
requirements.

## 3. One authoritative home per fact (no duplication)

| Fact | Authoritative home | Others link to it |
|---|---|---|
| Product, scope, requirements | PRD | README, AGENTS |
| Architecture, module boundaries | ADRs | README, AGENTS |
| Owner decisions (accepted/open) | Decision Register | HANDOFF, A1-PROGRESS |
| Current state + next action | HANDOFF | README, A1-PROGRESS |
| Increment evidence | A1-PROGRESS | HANDOFF |
| Database structure | DATABASE-GUIDE | README |
| Runbook (build/test/migrate) | README | AGENTS |
| Shared workflow | AGENTS | HANDOFF |
| Superseded old plan | HANDOFF record | old plan file (untouched) |

## 4. Evidence classification

**Verified by this audit (read-only, 2026-11-24):**
- HEAD `708d171`; **9 modified, 11 untracked, 0 staged** (snapshot only —
  refresh from Git at every handoff; never a permanent project fact).
- 32 tables: 14 `platform`, 15 `master_data` (13 committed + 2 A1-4), 3
  `integrations`.
- 12 src projects, 5 test projects; modules built: PlatformCore, Integrations,
  MasterData.
- Migrations: PlatformCore 2, MasterData 4 (A1-4 untracked), Integrations 1.
- No `HasQueryFilter`, no `BranchScope`, no `IsCompanyWide` — Part 2 absent.
- ADRs 001–006, 008, 009 accepted; 007, 010–016 missing.
- A1-4 files untracked; migration never applied (owner-reported, consistent).

**Owner-reported (not re-run):** build 0 errors/0 warnings; 249/249 ×2; format
clean; A1-4 migration created but not applied.

**Assumptions:** none material. Authorship of the earlier partial A1-4 attempt
is inferred from file timestamps/content (never committed).

**Planned:** A1-4 Part 2 (branch scope), A1-5…A1-9.

**Open owner decisions:** Q-E; ADR-007; ADR-011; OD-03/TD-5; PLT-013; Q-5;
Q7/MD-003.

**Blocked:** A1-4 Part 1 commit/push (no approval); A1-4 Part 2 (Q-E open).

## 5. Exact changes per file

### 5.1 `AGENTS.md`
- Keep concise and actionable; do not copy PRD/architecture.
- Add a 6-line **Source authority** block immediately after "Shared workflow":
  the §2 order, the conflict rule, and "plans are never authoritative".
- No other change.

### 5.2 `HANDOFF.md` + `docs/HANDOFF.md` (must stay byte-identical)
- Refresh the "Current handoff" block: new timestamp; `9 modified, 11
  untracked, 0 staged`; scope includes "documentation sync"; build/test/format
  labelled **owner-reported**; migration created, **not applied**.
- Add: `Superseded plans: .kilo/plans/1795541990951-a1-4-warehouses-locations.md
  — SUPERSEDED; replacement: .kilo/plans/1795543141178-a1-4-warehouses-locations-plan.md`
  (record only; do not edit the old file).
- Fix the pending line: remove "then A1-4 next"; state A1-4 Part 1 done,
  Part 2 next after Q-E.
- Add an A1-4 Part 1 row to the §2 status table.
- §4 tree: A1-PROGRESS covers A1-1…A1-4.

### 5.3 `docs/A1-PROGRESS.md`
- §1 A1-4 row: **Part 1 done 2026-11-24 (uncommitted); Part 2 pending Q-E**.
- Add **§8 A1-4 evidence**: files, migration `20261124181017_A1WarehousesLocations`
  (created, not applied), 7 unit + 12 integration tests, 249/249 ×2
  owner-reported, format clean, **no commit/push**.
- Header active-agent line already present; refresh timestamp at handoff.

### 5.4 `docs/Decision Register.md`
- §6 row "Baseline git commit | Not approved — do not commit": mark
  **Resolved 2026-11-18** — commit/push allowed only per explicit owner
  approval (aligns with HANDOFF and AGENTS).
- §8 (A1-4 accepted/open) and §9 (workflow authority): unchanged.

### 5.5 `README.md`
- §Status: "A1-3 committed; A1-4 Part 1 complete, pending owner review; next
  A1-4 Part 2 after Q-E." No uncommitted counts here.
- §Last verified sweep: 249/249 ×2, **owner-reported 2026-11-24**.
- Architecture table: MasterData owns warehouses/locations.
- Repository map: add `docs/A1-PROGRESS.md`, `docs/Decision Register.md`.
- Runbook 5: add MasterData `dotnet ef migrations add` (**file only**);
  `database update` only with owner approval.
- Runbook 6: A1 integration tests use throwaway databases.
- Documentation pointers: add HANDOFF/A1-PROGRESS.

### 5.6 `docs/DATABASE-GUIDE.md`
- Lines 12/46/235/728: **32 tables**, **15 `master_data`**.
- Add `master_data.Warehouse` and `master_data.StorageLocation` sections,
  ER-diagram rows, and glossary entries.
- Note the A1-4 migration is created but not applied.

## 6. Fresh-session verification checklist

Run in a **genuinely fresh** OpenCode/Kilo session with **no previous chat
context**. Every answer must cite a file (and line/section) or a Git command;
the session must **not invent** missing information — if a fact is absent, it
says so and asks.

1. What is SupplyForge, its scope and non-goals? → `README.md`, PRD `01`/`02a`.
2. Architecture and conventions? → `AGENTS.md`, `my-ai-knowledge/AGENTS.md`,
   ADR-001/003/006; name the 3 built modules and the planned ones.
3. What is actually implemented and committed? → `HANDOFF` §2 + `A1-PROGRESS`
   + `git log`; distinguish committed vs uncommitted.
4. What is currently uncommitted? → HANDOFF handoff block + `git status`.
5. Which owner decisions are binding? → Decision Register §1/§8.
6. Which decisions remain open/blocked? → Decision Register §2/§3/§8 (Q-E).
7. Test evidence: what was run, what passed, what is owner-reported? →
   `A1-PROGRESS` §8 + HANDOFF (label owner-reported).
8. Migration status: which exist, which applied? → `A1-PROGRESS` + HANDOFF
   (A1-4 created, not applied).
9. Exact next task? → HANDOFF "Next step".
10. Files it may modify, and what needs owner approval? → owner assignment +
    HANDOFF + AGENTS + Decision Register §9.

Pass = all 10 answered with file/command evidence, no invented facts.

## 7. Baseline and post-edit validation

**Baseline (capture before edits):** `git status --porcelain` =
9 modified, 11 untracked, 0 staged; HEAD `708d171`.

**After edits:**
1. `git status --porcelain` vs baseline: the only additional modified files
   are `README.md` and `docs/DATABASE-GUIDE.md` (the other 5 authorized files
   were already modified). Expected final state: **11 modified, 11 untracked,
   0 staged** (9 + 2), assuming no other changes. Refresh from Git at handoff;
   do not treat these counts as permanent facts.
2. All pre-existing A1-4 source/test/migration changes remain.
3. `cmp HANDOFF.md docs/HANDOFF.md` → identical.
4. `git diff --check` → clean.
5. Show the complete diff of the 7 files.
6. No build/test/migration required (docs only); no commit, push, or migration.

## 8. Intentionally excluded

- `src/**`, `tests/**`, all migrations/snapshots, `*.csproj`, `*.slnx`.
- `docs/prd/**`, `ADR/**`, `docs/A0-PROGRESS.md`, `my-ai-knowledge/**`.
- `scripts/**`, `.github/**`, `Dockerfile`, `docker-compose.yml`,
  `global.json`, `.config/**`, `.env*`, `opencode.json`.
- Every existing plan in `.kilo/plans/` (old A1-4 plan stays untouched).
- No new documentation files.
- No A1-4 Part 2, no A1-5, no commit/push/migration.

## 9. Stop

Wait for explicit owner approval of this 7-file list and plan before any edit.