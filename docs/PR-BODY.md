# Group A defect fixes (FUL-IDEM-04, INB-037/040/041, PLT-SEC-10, FIN-036 hunk)

> Prepared 2026-12-19. `gh` is not installed/authenticated on the agent
> machine, so this body was committed instead of opening the PR directly.
> Compare URL: https://github.com/AhmadZaqiq/SupplyForge/compare/main...fix/d14-inert-by-default
> CI status for the head commit could **not** be verified from the agent
> machine — check GitHub Actions before merging. Do not merge blind.

## Summary

This PR contains **only** Group A defect fixes plus two regression tests,
committed locally on `fix/defects-a` (4 commits), ff-only merged into
`fix/d14-inert-by-default`, and both branches pushed to origin:

- `56d54e0` fix: FUL-IDEM-04 (FulfillmentService.CreateClaim/PackDispatch/Pick hashing + load-before-claim),
  INB-037/040/041 (SupplierReturnService source-line validation),
  PLT-SEC-10 (PermissionResolver `IsActive` gate),
  FIN-036 (`InvoiceGenerationService.IsFinalDispatchForLineAsync` hunk only —
  `gen.Id != generation.Id` exclusion).
- `99d0892` test: PLT-SEC-10 inactive user permissions (`PLT_SEC_10_InactiveUserTests`).
- `31ae4fa` test: FIN-036 rounding remainder regression sequential
  (`FIN_036_TwoPartialDispatches_RoundingRemainder_AbsorbedByFinal_Regression`).
- `2512e3c` docs: refresh HANDOFF §2 and PR-BODY for fix/defects-a (Group A + FIN-036 regression test).

### What this PR does NOT contain
- **No B3 Reporting code.** B3 lives only on local branch `wip/b3-snapshot-2026-12-19` (commit `aed3c94`; bundle `~/backups/SupplyForge-b3-snapshot-20261219.bundle`). B3 D1–D11 are still unapproved (planning only).
  Specifically excluded: `ReservationService.cs`, `StockMovementPoster.cs`, `InventoryDbContext.cs` Version changes, Reporting module, Host DI, both B3 migrations (`20261217015630_B3InventoryVersionColumn`, `20261217015803_B3InitialReporting`).
- **No FIN-036 race proof.** The FIN-036 hunk (`gen.Id != generation.Id`) is algebraically equivalent to the old logic for sequential execution; the regression test passes on both old and new. The race is NOT proven by this test.
- **No new migrations.** This PR contains no migration files.

## Tests

- Full local gate (`scripts/test-all.sh`, single invocation): **1374/1374, 18 projects, EXIT=0** on final tip `2512e3c` (`fix/d14-inert-by-default`, pushed to origin). Touched projects green: PlatformCore.UnitTests 83/0, Finance.UnitTests 232/0, PlatformCore.IntegrationTests 302/0, Finance.IntegrationTests 113/0. `AllMigrationsApplyFromScratchTests` 1/1 passes alone.
- `dotnet build`: 0 errors (16 pre-existing NU1903 warnings). `dotnet format --verify-no-changes`: exit 0.

## Migrations

This PR contains no new migrations. Dev-DB drift note: the dev DB has 51 migrations
applied (2 more than this branch — exactly the two B3 migrations), applied by an
unidentified actor after the 2026-12-16 authorization. Prod/other environments:
apply per `docs/MIGRATION-APPLY-READINESS.md` order after backup. Rollback = backup
restore (never EF Down on populated DBs).

## Decisions / risks

- B-12 Option B: Finance HTTP is CompanyAdministrator-only; widening needs a separate decision.
- FIN-014 is AP-side per PRD; AR reversal attached to FIN-030 (Register 2026-12-16).
- ADR-017…019 remain Proposed — nothing in this PR depends on them.

## Open items

- Confirm GitHub Actions green for head commit before merging.
- Merge to `main` NOT approved (owner decision pending).
- Owner decision pending on B3 D1–D11 (separate slice).
