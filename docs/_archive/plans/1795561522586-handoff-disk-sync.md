# Plan — Sync HANDOFF/A1-PROGRESS docs with disk (no commit)

Goal: remove the doc-vs-disk contradictions found in the audit. Documentation only. **No commit, no push, no migration, no source/test change.** Both `HANDOFF.md` and `docs/HANDOFF.md` must stay byte-identical (edit `docs/HANDOFF.md`, then `cp docs/HANDOFF.md HANDOFF.md`; verify with `git diff --no-index --stat HANDOFF.md docs/HANDOFF.md` = empty).

## Resolved inputs (owner, 2026-11-25)
- **Sweep re-run:** `2026-11-25` — build 0 errors, **249/249 passed** (MasterData.UnitTests 24, Architecture 17, PlatformCore.UnitTests 68, MasterData.IntegrationTests 48, PlatformCore.IntegrationTests 92), `dotnet format` exit 0, docker healthy. Saved at `/tmp/test-run-a1-4-verify.txt`.
- **Q-E: DECIDED — option (a).** Explicit system scope for seed, migration and later background jobs; fail closed by default; never reachable from HTTP. Part 2 still **not started**.

## Tasks (in order)
1. `docs/HANDOFF.md` §2 "Current handoff" (lines 20–32) — rewrite:
   - `Last refreshed:` → `2026-11-25T00:00:00Z` (use actual UTC at edit time).
   - `Active agent: none` (unchanged).
   - `Last commit: eb5d9a0 (docs fix). A1-4 Part 1 code is 93b28c0; e67007c docs sync.`
   - `Git status: 6 untracked (.kilo/plans/), 0 modified, 0 staged` — re-verify with `git status --porcelain`; adjust only if the count changed (this sync itself will add 3 modified files at handoff time, so state the pre-sync count and note "before this docs sync").
   - `Test: 249/249 ×2 — verified (owner-reported; A1-4 log was not saved). Owner re-ran the full sweep 2026-11-25 → build 0 errors, 249/249 passed (MasterData.UnitTests 24, Architecture 17, PlatformCore.UnitTests 68, MasterData.IntegrationTests 48, PlatformCore.IntegrationTests 92), format exit 0, docker healthy; saved /tmp/test-run-a1-4-verify.txt.`
   - `Next step: A1-4 Part 2 (branch scope) — Q-E decided (option a); Part 2 not started.`
   - Add bullet: `Q-E (decided 2026-11-25, option a): explicit system scope for seed, migration and later background jobs; fail closed by default; never reachable from HTTP. Part 2 not started.`
2. `docs/HANDOFF.md` §1c "Part 1 scope" — replace `No commit/push in Part 1 (owner: review first).` with: `Part 1 was committed and pushed after owner review — 93b28c0 (code), e67007c + eb5d9a0 (docs sync).`
3. `docs/HANDOFF.md` §9 — append after the test-failure rule:
   `8. **Several AI tools use this repo (OpenCode, Kilo).** Trust the disk, git log and HANDOFF, never chat memory. End every session by updating section 2 and committing, or by listing every uncommitted file.`
4. `docs/HANDOFF.md` §10 item 4 — change `**Next increment: A1-4 (warehouses + locations)**` to `**Next: A1-4 Part 2 (branch scope) — Q-E decided (option a); then A1-5**`.
5. `docs/A1-PROGRESS.md` §8 verification — append: `- Owner re-ran the full sweep 2026-11-25 → build 0 errors, 249/249 (24/17/68/48/92), format exit 0, docker healthy; saved /tmp/test-run-a1-4-verify.txt.` Update header line 6 `Last handoff` to the new timestamp; update §1c Q-E line and §1 row A1-4 status to `Part 1 committed; Part 2 pending (Q-E decided 2026-11-25, option a)`.
6. Copy `docs/HANDOFF.md` → `HANDOFF.md`. Run and show:
   - `git status --porcelain` (expect 6 untracked `.kilo/plans/` + 3 modified: `HANDOFF.md`, `docs/HANDOFF.md`, `docs/A1-PROGRESS.md`)
   - `git diff -- HANDOFF.md docs/HANDOFF.md docs/A1-PROGRESS.md`
   - `git diff --no-index --stat HANDOFF.md docs/HANDOFF.md` (expect empty)
7. Stop. Do not commit. Wait for owner.

## Validation
- `git diff --stat` shows exactly 3 modified files, 0 staged, no `.cs`/migration/config touched.
- Both HANDOFF files byte-identical.
- Q-E recorded as decided (option a) in HANDOFF §2 and A1-PROGRESS §1c/§1.

## Out of scope
- Source/test/migration changes, commit, push, `dotnet ef database update`, A1-4 Part 2 implementation.