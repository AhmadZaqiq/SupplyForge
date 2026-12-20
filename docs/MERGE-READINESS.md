# Merge Readiness — main ← fix/d14-inert-by-default (2026-12-19)

**No merge was performed.** Dry runs used `git merge-tree --write-tree`
(read-only, writes only temporary objects). Verified 2026-12-19.

## Topology (linear — fast-forwardable)

```
main 4161e1f ──(+79)── fix/d14-inert-by-default 056bdb6
```

- `main` is the merge-base of `fix/d14-inert-by-default` (`merge-base` = `4161e1f`, i.e. `main` itself), so `main` is a direct ancestor: a pure fast-forward is possible.
- `fix/plt-032-failclosed` (1c4656d) is fully contained in `fix/d14-inert-by-default`; merging d14 brings plt with it. No separate plt merge needed.
- `fix/d14-inert-by-default` is up to date with `origin/fix/d14-inert-by-default` (local SHA == remote SHA == `056bdb6`).
- Zero commits on `main` outside `fix/d14-inert-by-default` (`main..d14 = 0`, `d14..main = 79`).

## PR-size facts (read-only, against `main`)

| Fact | Value |
|---|---|
| Commits `main..fix/d14-inert-by-default` | 79 |
| `git rev-list --left-right --count main...fix/d14-inert-by-default` | 0 / 79 (main contributes 0; d14 contributes 79) |
| `git diff --stat main...fix/d14-inert-by-default` | 453 files changed, 83910 insertions(+), 417 deletions(-) |
| `git merge-tree --write-tree main fix/d14-inert-by-default` | exit 0, tree `63bad192…`, **no CONFLICT lines** — clean fast-forward |

## Verification (this branch, final tip)

| Check | Result |
|---|---|
| `dotnet build` | 0 errors (16 pre-existing NU1903 warnings) |
| `dotnet format --verify-no-changes` | exit 0 |
| Full gate `scripts/test-all.sh` (18 projects) | **1374/1374, EXIT=0** on tip `e1626c2` (056bdb6 is docs-only on top) |
| Migrations on this branch (excluding Designer/Snapshot) | 49 across 10 contexts |
| Dev DB `__EFMigrationsHistory` | 51 applied — 2 more than this branch's 49; the extra 2 are the B3 migrations, applied by an unidentified actor (read-only finding, unexplained) |
| B3 Reporting code | ONLY on local branch `wip/b3-snapshot-2026-12-19` (`aed3c94`); NOT on this branch, NOT in this PR |
| CI on GitHub (`.github/workflows/ci.yml`) | **unverified from this machine** (`gh` unavailable locally). CI triggers on push to `main` and PRs to `main`. Runs the same 18 test projects as `scripts/test-all.sh`, sequentially, plus `dotnet build`, `dotnet format --verify-no-changes`, and Host container image build. |
| Bundle (B3 snapshot) | `~/backups/SupplyForge-b3-snapshot-20261219.bundle` (`git bundle verify` OK) |

## CI check (`.github/workflows/ci.yml`)

Single workflow `CI` on ubuntu-latest: .NET SDK setup → restore → build → format verify (`dotnet format SupplyForge.slnx --verify-no-changes`) → Host container image build → SQL Server container → sequential test steps (unit: Inventory, PlatformCore, MasterData, Procurement, Inbound, Finance, Sales, Shipping; architecture; integration: Inventory, PlatformCore, MasterData, Procurement, Inbound, Finance, Sales, Shipping, Fulfillment) → container teardown (`if: always()`).

- CI runs **all 18 test projects** from `scripts/test-all.sh` exactly once, in the same order (unit → architecture → integration). Set-equality with `scripts/test-all.sh` confirmed.
- The only local-gate step CI does not replicate is none: CI covers build, format, container build, and all 18 test projects.
- `AllMigrationsApplyFromScratchTests` (migration scratch-apply) is covered by the test run.

## Recommended merge

Merge `fix/d14-inert-by-default` → `main` directly (fast-forward, or `--no-ff` if a merge commit is wanted for the record). `fix/plt-032-failclosed` is fully contained, so a separate plt merge adds nothing.

Pre-merge checklist:
1. Full local gate green at merge tip — verified (1374/1374, EXIT=0).
2. Owner resolves the migration-apply window separately (`docs/MIGRATION-APPLY-READINESS.md`) — merging code does not apply any migration.
3. **Owner must check GitHub Actions on the `fix/d14-inert-by-default` → `main` pull request and confirm CI is green before merging.** CI is unverified from this machine (`gh` unavailable locally); PR body is in `docs/PR-BODY.md`.
4. No force-push / history rewrite involved.

## Verdict

**READY**: the merge is a conflict-free fast-forward; gate is green (1374/1374, EXIT=0); all that remains is the owner opening the PR (from `docs/PR-BODY.md`) and confirming GitHub Actions CI is green before merging.
