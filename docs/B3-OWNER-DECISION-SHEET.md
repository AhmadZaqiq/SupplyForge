# B3 owner decision sheet (B4-9)

**Status:** documentation only — no B3 code is in `feat/b4-hardening` / this PR.
B3 Reporting code lives only on local branch `wip/b3-snapshot-2026-12-19`
(commit `aed3c946d4e87deb485a631f76c22f306799628c`; bundle
`~/backups/SupplyForge-b3-snapshot-20261219.bundle`). B3 D1–D11 are still
unapproved (planning only). This sheet records the decisions the owner must
make before B3 can proceed as a separate slice after B4 merges to `main`.

## Source of truth

- `docs/Decision Register.md` §2 (OD-n awaiting owner approval) and §3 (Q-n
  open questions) override this sheet. Where they disagree, the register wins.
- `docs/A1-PROGRESS.md` §1b (A1-3 design decisions D1–D17 and Q1–Q7).
- `docs/HANDOFF.md` §2 (dev-DB drift, branch state).

## Decisions pending owner approval

| # | Decision | Depends on | Blocked work | Decide by |
|---|----------|------------|--------------|-----------|
| 1 | OD-05 / ADR-019: Credit override contract (SAL-061) | ADR-019 (Proposed) | SAL-061 credit-override path, AR credit-note override | A3+ |
| 2 | ADR-007: Approval engine (accept or reject Proposed draft) | ADR-007.md (drafted) | INV-041 threshold approval, PRC-003/004, FUL-004 dependents | Before A1 costing / next slice |
| 3 | B-12: HTTP permission matrix (Option B approved 2026-12-15) | — | Finance/Inbound HTTP widening beyond administrators-only | Already decided — record only |
| 4 | B3 D1–D11 (FIN-020 plan) | `docs/FIN-020-PLAN.md` | B1 Invoice generation INC1+ | INC1 authorized; D1/D2 Accepted |

## Dev-DB drift (read-only, no action without owner decision)

- Dev DB `__EFMigrationsHistory`: 51 migrations applied; this branch: 49.
- Dev DB ahead by exactly 2 — both B3 migrations
  (`inventory.20261217015630_B3InventoryVersionColumn`,
  `reporting.20261217015803_B3InitialReporting`), applied by an unidentified
  actor after the 2026-12-16 authorization. Pre-migration backup:
  `~/backups/SupplyForge-pre-migration-20261216.bak` (2026-12-16 05:34).
- No restore/cleanup without a separate owner decision.

## Branches affected by B4 merge (post-merge cleanup)

After `feat/b4-hardening` merges to `main` (merge commit, no squash/rebase):
- Delete `fix/plt-032-failclosed` (at `1c4656d`, not merged to `main`).
- Delete `fix/d14-inert-by-default` (landed in `main` via PR #2 `ebf094d`).
- Delete `feat/b4-hardening` (after ancestor check vs `main`).
- Push `wip/b3-snapshot-2026-12-19` to origin expecting SHA
  `aed3c946d4e87deb485a631f76c22f306799628c`.

Never delete `main`, `fix/d14-inert-by-default`, or `fix/plt-032-failclosed`
until the above post-merge sequence is complete. Never touch
`wip/b3-snapshot-2026-12-19` contents.

## Not approved in this PR

- No B3 Reporting code, no B3 migrations, no FIN-036 race proof, no new
  migrations, no ADR-017…019 (Proposed — stop-and-ask).
