# Merge Readiness — main ← fix/plt-032-failclosed, ← fix/d14-inert-by-default (2026-12-16)

**No merge was performed.** Dry runs used `git merge-tree --write-tree`
(read-only). Verified 2026-12-16 after `git fetch`.

## Topology (linear — both fast-forwardable)

```
main 4161e1f ──(+4)── plt 1c4656d ──(+69)── d14 21d0aff
```

- `main` is ancestor of both (`merge-base` = `4161e1f` for both).
- `fix/plt-032-failclosed` is ancestor of `fix/d14-inert-by-default`.
- Zero commits on `main` outside either branch (`plt..main = 0`,
  `d14..main = 0`). Stale local/remote branches `fix/ci-shipping-tests`,
  `fix/fin-027-awaiting-invoice` and `wip/checkpoint-2026-12-08` had zero
  unique commits vs `fix/d14-inert-by-default` (proven via
  `git merge-base --is-ancestor` = exit 0 and `git log d14..<branch>` empty)
  and were deleted 2026-12-16; recovery SHAs recorded in `docs/HANDOFF.md`.
- Counts: main..plt = 4 · plt..d14 = 69 · main..d14 = 73.

The 4 plt commits: PLT-032 fail-closed fix + HANDOFF update, Inventory
CI-fix, B1/B2 Finance + Procurement A2 + Inbound module (`1c4656d`).

## Dry-run results

| Merge | Command | Result |
|---|---|---|
| main ← plt | `git merge-tree --write-tree main fix/plt-032-failclosed` | exit 0, tree `283dd0a…` — **clean, no conflicts** (pure fast-forward) |
| main ← d14 | `git merge-tree --write-tree main fix/d14-inert-by-default` | exit 0, tree `7c4ef8a5996031da78bd30ee17c5ce7f80d91284` — **clean, no conflicts** (fast-forward to `21d0aff`) |

No conflicted files expected in either direction because there is no
divergence: every commit is reachable in order.

## CI check (`.github/workflows/ci.yml`)

Single workflow `CI` on ubuntu-latest: .NET SDK setup → restore → build →
format verify (`dotnet format --verify-no-changes` equivalent step) →
Host container image build → SQL Server container → sequential test steps
(unit: Inventory, PlatformCore, MasterData, Procurement, Inbound,
Finance, Sales, Shipping; architecture; integration: same 8 modules) →
container teardown (`if: always()`).

Gaps found (updated 2026-12-16):

1. ~~**Fulfillment tests are not run in CI**~~ — **RESOLVED 2026-12-16**:
   `Run integration tests (Fulfillment)` step added to ci.yml; CI now runs
   all 18 test projects from `scripts/test-all.sh` exactly once (verified
   by set-equality check + YAML parse; actionlint unavailable offline).
   There is no Fulfillment.UnitTests project.
2. CI runs 8 of the local gate's 18 projects by module steps (unit +
   integration pairs) — coverage is equivalent locally, but the
   PlatformCore **HTTP** tests (host-process, incl. `FinanceArHttpTests`)
   run inside PlatformCore.IntegrationTests, which CI does execute.
   No FinanceArHttp-specific CI step is needed.
3. CI has no migration-apply step (by design — migrations are file-only;
   scratch-apply is covered by `AllMigrationsApplyFromScratchTests`).

## Recommended merge order

Option A (preferred, one step): merge `fix/d14-inert-by-default` →
`main` directly (fast-forward, or `--no-ff` if a merge commit is wanted
for the record). plt is fully contained, so a separate plt merge adds
nothing. `fix/plt-032-failclosed` remains (not deleted — it is the
protected plt branch per the owner scope); the zero-unique-commit
branches were already deleted (see recovery table in `docs/HANDOFF.md`).

Option B (staged): plt → main (FF, 4 commits), verify CI green, then
d14 → main (FF, 68 commits). Useful only if the owner wants a green-CI
checkpoint after the PLT-032 fix before the larger d14 landing.

Pre-merge checklist either way:

1. ~~Add Fulfillment CI steps (gap 1)~~ — done 2026-12-16 (see gap 1).
2. Full local gate green at merge tip (last verified: FIN-HTTP INC3
   1367/1367 at `a72b466`; re-run if CI steps change).
3. Owner resolves the migration-apply window separately
   (`docs/MIGRATION-APPLY-READINESS.md`) — merging code does not apply
   any migration.
4. No force-push/history rewrite involved in either option.

## Verdict

**READY**: both merges are conflict-free fast-forwards; the Fulfillment
CI gap is closed (2026-12-16).
