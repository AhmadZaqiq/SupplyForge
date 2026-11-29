# SupplyForge — Repository Organization & Maintainability Audit Plan (Final)

**Status:** Read-only audit; no source edits.  
**Scope:** 12 audit areas specified in the task.  
**Output:** Prioritized maintenance plan for owner approval.

---

## Factual Corrections (Verified)

| Item | Previous Claim | Actual (verified) |
|------|----------------|-------------------|
| Module directories under `src/Modules/` | 10 (3 built, 7 planned) | **11 total** — 3 built (Integrations, MasterData, PlatformCore), **8 planned but empty** (Finance, Fulfillment, Inbound, Inventory, Procurement, Reporting, Sales, Shipping) |
| PRD files in `docs/prd/` | 34 split files + INDEX.md | **34 section files** + `INDEX.md` + 3 appendix files + `_archive/` = 39 entries |
| `.kilo/plans/` files | 5 files | **6 files** (5 historical + this audit plan) |
| `DATABASE-GUIDE.md` size | 771 lines | **771 lines** (confirmed) |
| `A1-PROGRESS.md` size | 526 lines | **526 lines** (confirmed) |
| Test projects | 5 | **5** (ArchitectureTests, PlatformCore.UnitTests, PlatformCore.IntegrationTests, MasterData.UnitTests, MasterData.IntegrationTests) |
| Test count | 249 | **249** (owner-reported: 17 arch + 68 PC unit + 92 PC int + 24 MD unit + 48 MD int) |
| `.gitignore` missing patterns | `.kilo/`, `**/bin/`, `**/obj/` | Confirmed missing `**/bin/`, `**/obj/`; `.kilo/` not ignored |

---

## Task Classification Framework

### Category A: Safe Cleanup & Organization (Low Risk, High Value)
- No code changes, no test impact, reversible, addresses actual clutter

### Category B: Engineering Improvements Requiring Evidence (Medium Risk)
- Requires test execution evidence before/after, may affect CI/test behavior

### Category C: Security Hardening Requiring Separate Review (High Risk)
- Security-sensitive, requires dedicated review, not part of this cleanup

---

## Category A: Safe Cleanup & Organization (APPROVAL REQUIRED)

### A1. Add missing `.gitignore` patterns for build artifacts
**Why:** `bin/` and `obj/` directories exist in module subdirectories and are not ignored. Clutters `git status` and risks accidental commits.

**Files to modify:**
- `.gitignore` — add:
  ```
  **/bin/
  **/obj/
  ```

**Risk:** None. Standard .NET patterns.

**Verification:**
```bash
git status --porcelain | grep -E "bin/|obj/" || echo "CLEAN"
```

---

### A2. Decide `.kilo/plans/` tracking strategy (NO STAGING/COMMIT WITHOUT SEPARATE APPROVAL)
**Why:** `.kilo/plans/` has 6 files. Currently untracked. HANDOFF.md references specific plan files by path (e.g., superseded plan). Fresh clones need this context for handoff verification.

**Options:**
1. **Add to `.gitignore`** — plans stay local-only; fresh clones lose handoff context.
2. **Make trackable** (remove from `.gitignore` if present, do `git add .kilo/plans/`) — preserves handoff context in repo history. **No staging/commit without separate explicit owner approval.**
3. **Track only `.kilo/plans/README.md`** — index tracked, individual plans gitignored.

**Recommendation:** Option 2 (make trackable). HANDOFF §2 explicitly references `.kilo/plans/1795541990951-a1-4-warehouses-locations.md` as superseded. Losing this context in fresh clones breaks the "verify handoff against repo" protocol.

**Files to modify:**
- `.gitignore` — **ensure `.kilo/` is NOT ignored** (remove if present)
- `.kilo/plans/` — make trackable (git add), **do not stage/commit without separate approval**

**Risk:** Low. Plans are markdown, small, no secrets.

**Verification:**
```bash
git ls-files .kilo/plans/  # should list files after git add
git status --porcelain .kilo/plans/  # should show as "new file" (untracked -> staged) or committed
```

---

### A3. Create `.kilo/plans/README.md` (only if A2 Option 2 chosen)
**Why:** Plan lifecycle documentation (active, superseded, archived) aids maintainability.

**Files to create:**
- `.kilo/plans/README.md`

**Risk:** None.

---

### A4. DO NOT archive `adr-review-report.md` without owner approval
**Why:** Inspection reveals unique historical information NOT in Decision Register:
- Per-ADR trade-off tables with risk analysis
- Cross-check matrix (ADR-001 leaf contracts vs library Clean Architecture, ADR-003 no distributed TXN vs MOD-TXN-01, etc.)
- Gaps table (PRD never names ADR-010/012, missing ADR-014 currency file)
- Verification performed log (what was read, grepped, disk-checked)
- Limitations (cannot verify against owner's original lost ADR documents)
- Original review request text (superseded by acceptance)

**Decision Register §1** records acceptance outcomes only. The report contains the *reasoning* and *reconstruction evidence*. Archival would lose this context.

**Action:** **Leave in place.** Do not move or delete. Re-evaluate if owner requests cleanup.

**Files:** None modified.

---

### A5. Create `scripts/README.md` documenting all 3 scripts
**Why:** `scripts/` has 3 executable scripts with no usage documentation. This is actual maintainability friction.

**Script Summary (verified):**

| Script | Purpose | Key Arguments | Exit Codes | Prerequisites |
|--------|---------|---------------|------------|---------------|
| `quota-status.sh` | Read OpenCode usage limits from official endpoint | `--json` (raw output) | 0=OK, 10=WARNING, 20=EXHAUSTED, 3=UNKNOWN, 1=error | `opencode` CLI, `jq`, signed-in OpenCode session |
| `checkpoint.sh` | Safe pre-quota checkpoint: verify → stage explicit paths → guards → commit → push → prove | `--verify-only`, `--dry-run`, `--message`, `--verify-cmd`, `--no-verify`, `--allow-failing-verify`, `--allow-unchanged-handoff`, `--include-already-staged`, `--skip-push` | 0=VERIFIED, 1=usage error, 2=verify fail, 3=quota unknown, 4=forbidden file, 5=HANDOFF guard, 6=push fail, 7=behind origin | Git repo, both HANDOFF files tracked, verification command |
| `checkpoint-selftest.sh` | Regression tests for checkpoint.sh guards (19 cases in throwaway repos) | None | 0=all pass, 1=any fail | Bash, Git, throwaway repo creation |

**Files to create:**
- `scripts/README.md`

**Risk:** None.

---

### A6. Link `docs/pre-quota-checkpoint.md` from README and HANDOFF
**Why:** The checkpoint procedure is documented but not discoverable from main entry points.

**Files to modify:**
- `README.md` — add link in Runbook section (after §6 Tests and format)
- `HANDOFF.md` + `docs/HANDOFF.md` — add link in §11 (after "Full detail:" line)
- **Must keep both HANDOFF files byte-identical after edit**

**Risk:** None. Documentation-only.

---

## Category B: Engineering Improvements Requiring Evidence (DEFERRED)

### B1. Investigate and fix xUnit parallelism contention (D0 finding)
**Why:** HANDOFF §12 documents measured contention: 4 testhosts + 4 Host processes, 110% CPU, RAM 4.2→1.6 GB, swap 22 MB/s. Root cause not proven. Current CI runs all tests in parallel (`dotnet test` with no parallelism cap).

**Status:** **Deferred.** Do not implement without:
1. Local test run evidence with proposed config
2. Owner approval of specific config (`.runsettings` vs `xunit.runner.json`)
3. CI duration/resource comparison before/after

---

### B2. Verify `/slice` and `/req` custom commands work
**Why:** HANDOFF §2 states commands "exist but were not exercised in the last session."

**Status:** **Deferred.** Test in a fresh session (not part of this audit).

---

## Category C: Security Hardening (SEPARATE REVIEW REQUIRED)

### C1. Docker non-root user + non-sa SQL connection
**Why:** D0 findings #4: Dockerfile runs as root, app connects as `sa`.

**Status:** **Deferred to separate security review.** Do not implement in this cleanup.

---

## Items Explicitly NOT Recommended

| Item | Reason |
|------|--------|
| Split `DATABASE-GUIDE.md` (771 lines) | No demonstrated navigation/maintenance problem; single file is searchable |
| Split `A1-PROGRESS.md` (526 lines) | No demonstrated problem; evidence sections serve traceability |
| Create `CONTRIBUTING.md` | No human contributors currently; adds maintenance burden |
| Create `ADR/README.md` | Decision Register §1 already serves as index |
| Add `.gitkeep` to 8 empty module dirs | No value; directories exist as placeholders per ADR-001 |
| Add explicit permissions to `opencode.json` | No specific security rationale; defaults work |
| Convert library workflows to OpenCode skills | No demonstrated discoverability problem |
| Code coverage configuration | No requirement; adds CI complexity |
| Archive `adr-review-report.md` | Contains unique historical reasoning not in Decision Register |

---

## Final Exact File Allowlist (Category A Only)

### Files to Modify
| File | Change Type | Description |
|------|-------------|-------------|
| `.gitignore` | Modify | Add `**/bin/`, `**/obj/`; ensure `.kilo/` NOT ignored |
| `README.md` | Modify | Add link to `docs/pre-quota-checkpoint.md` in Runbook |
| `HANDOFF.md` | Modify | Add link to `docs/pre-quota-checkpoint.md` in §11 |
| `docs/HANDOFF.md` | Modify | **Byte-identical** to `HANDOFF.md` after edit |

### Files to Create
| File | Change Type | Description |
|------|-------------|-------------|
| `scripts/README.md` | Create | Document all 3 scripts with args, behavior, prerequisites, exit codes |
| `.kilo/plans/README.md` | Create | Plan lifecycle documentation (if A2 Option 2 approved) |

### Files to Make Trackable (No Stage/Commit Without Separate Approval)
| Path | Action |
|------|--------|
| `.kilo/plans/` | `git add .kilo/plans/` (stage only with owner approval) |

### Files That Remain Untouched (ALL Others)
- `docs/adr-review-report.md` — **leave in place**
- `DATABASE-GUIDE.md` — no split
- `A1-PROGRESS.md` — no split
- `opencode.json` — no permission changes
- `Dockerfile`, `docker-compose.yml` — no security changes
- `CONTRIBUTING.md`, `ADR/README.md`, `.gitkeep` files — not created
- `xunit.runner.json` / `.runsettings` — not created without evidence
- All source code (`src/**`), tests (`tests/**`), migrations (`**/Migrations/**`)
- PRD (`docs/prd/**`), ADRs (`ADR/**`), Decision Register, A0/A1-PROGRESS
- Library (`my-ai-knowledge/**`), CI (`.github/workflows/ci.yml`)
- Solution file (`SupplyForge.slnx`), `global.json`, `.env*`

---

## Verification Checklist (Post Category A Implementation)

```bash
# 1. Git status shows only expected changes
git status --porcelain

# 2. Build still passes
dotnet build

# 3. Tests still pass (249/249)
dotnet test

# 4. Format clean
dotnet format --verify-no-changes

# 5. HANDOFF files byte-identical
cmp HANDOFF.md docs/HANDOFF.md && echo "IDENTICAL"

# 6. No bin/obj in git status
git status --porcelain | grep -E "bin/|obj/" || echo "CLEAN"

# 7. .kilo/ NOT in .gitignore (or removed)
grep -E "^\.kilo/" .gitignore || echo "NOT IGNORED (correct)"

# 8. .kilo/plans/ trackable
git ls-files .kilo/plans/  # should list files after git add

# 9. scripts/README.md exists
test -f scripts/README.md && echo "EXISTS"

# 10. Links added to README and HANDOFF
grep -q "pre-quota-checkpoint" README.md && echo "README LINKED"
grep -q "pre-quota-checkpoint" HANDOFF.md && echo "HANDOFF LINKED"

# 11. adr-review-report.md still in place
test -f docs/adr-review-report.md && echo "IN PLACE (not archived)"

# 12. No source/test/migration changes
git diff --name-only HEAD -- "src/**" "tests/**" "**/Migrations/**" | grep -q . && echo "UNEXPECTED CHANGES" || echo "SOURCE CLEAN"
```

---

## Open Questions for Owner

1. **`.kilo/plans/` tracking**: Make trackable (Option 2) or gitignore (Option 1)? HANDOFF references specific plan paths.
2. **Category A items A1, A3, A5, A6**: Approve as a group?
3. **Category B/C items**: Confirm deferral as stated?
4. **Verification**: Run verification checklist after implementation?

---

**End of Final Audit Plan** — Ready for owner review and approval.