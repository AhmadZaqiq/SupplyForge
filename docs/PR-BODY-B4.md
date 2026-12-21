# feat: B4 security and ops hardening (no B3)

> Prepared 2026-12-20. `gh` IS installed/authenticated (`~/.local/bin/gh`, user `AhmadZaqiq`), so this PR is opened directly via `gh pr create`.
> Compare URL: https://github.com/AhmadZaqiq/SupplyForge/compare/main...feat/b4-hardening
> CI status: wait for `gh pr checks <n>` to go green before merging. Do not merge blind.

## Summary

This PR contains **only** B4 security and ops hardening, committed on `feat/b4-hardening` (3 commits) and pushed to origin:

- `f907c51` feat(b4): B4-1 run the Host container as the non-root `app` user (`USER app` before `ENTRYPOINT`; verified `uid=1654(app)`, `/health` 200).
- `98186c4` B4-2: HTTP hardening — security headers (X-Content-Type-Options nosniff, X-Frame-Options DENY, Referrer-Policy no-referrer, CSP default-src 'none'); Cache-Control: no-store on `/api/v1/auth/*`; 10 MB request-body limit (413); CORS default empty (no `Access-Control-Allow-Origin` from non-allowed origins); HSTS/HTTPS conditional on `Security:EnforceHttps=true`; forwarded-headers before correlation/problem-details middleware; 4xx preservation; `_noRedirectClient`; login GET→POST.
- `4a36a21` B4-3..B4-7:
  - **B4-3:** `GET /health/ready` (anonymous) + `AddDbContextCheck<PlatformCoreDbContext>`; 200 healthy with DB / 503 on unreachable DB (no connection-string leak).
  - **B4-4:** `ApiKey` authentication scheme (header `X-Api-Key`) via `ApiKeyAuthenticationHandler` + `ApiKeyAuthFailureMiddleware`; `RequireAuthorization("ApiKey")` on `GET /api/v1/api-keys/me`; JWT does not satisfy the ApiKey scheme and an API key does not authenticate JWT-only endpoints; `missing_api_key` / `invalid_api_key` ProblemDetails bodies preserved.
  - **B4-5:** `B4_RefreshTokenConcurrencyTests` — 8 parallel refreshes → exactly one 200 OK, seven 401 `refresh_reuse`, exactly one rotated token row.
  - **B4-6:** `Microsoft.Bcl.Cryptography` pinned to `11.0.1` across Host + 7 test projects; NU1903 warnings cleared; `dotnet list package --vulnerable` reports none.
  - **B4-7:** app does NOT migrate at startup (no `Migrate`/`EnsureCreated` in `src`); `scripts/db/create-app-login.sql` (idempotent, least-privilege `supplyforge_app`: `db_datareader`+`db_datawriter`+`EXECUTE` only, no DDL); `scripts/db/backup.sh` (BACKUP WITH COMPRESSION + CHECKSUM + RESTORE VERIFYONLY); `scripts/db/restore.sh` (restore to new DB, MOVE, refuses overwrite without `--force-overwrite`). All verified against a throwaway DB on `supplyforge-sqlserver`; backup/restore round-trip confirmed.

### What this PR does NOT contain

- **No B3 Reporting code.** B3 lives only on local branch `wip/b3-snapshot-2026-12-19` (commit `aed3c94d4e87deb485a631f76c22f306799628c`; bundle `~/backups/SupplyForge-b3-snapshot-20261219.bundle`). B3 D1–D11 are still unapproved (planning only).
- **No new migrations.** This PR contains no migration files.
- **No fix/plt-032-failclosed, fix/d14-inert-by-default changes** — those are separate branches slated for deletion after this PR merges (ancestor check first).

## Tests

- B4 acceptance tests: **16/16 passed** (`B4_HardeningHttpTests` 7: 5 security-headers/readiness + 2 readiness; `B4_ApiKeyAuthTests` 8: valid/missing/invalid/revoked/expired key, JWT-vs-ApiKey scheme isolation, secret-never-logged; `B4_RefreshTokenConcurrencyTests` 1).
- Full local gate (`scripts/test-all.sh`, single invocation, 18 projects, sequential): target **1374/1374, EXIT=0** — in progress / to confirm on CI.
- `dotnet build`: 0 errors (16 pre-existing NU1903 warnings reduced by the Bcl.Cryptography pin; NU1510 remains pre-existing). `dotnet format --verify-no-changes`: exit 0.
- `dotnet list package --vulnerable`: no vulnerable packages.

## Migrations

This PR contains no new migrations and does NOT migrate at startup. Dev-DB drift note (read-only, no action in this PR): dev DB at 51 migrations (2 unexplained B3 migrations applied after 2026-12-16 authorization). Prod/other environments: apply per `docs/MIGRATION-APPLY-READINESS.md` order after backup. Rollback = backup restore (never EF Down on populated DBs).

## Decisions / risks

- B4-7 `create-app-login.sql`: fixes a `role_principal_id` → `principal_id` column-reference bug found when run against a real DB; idempotent re-run is safe.
- B4-7 `restore.sh`: refuses to overwrite an existing database unless `--force-overwrite` is supplied (throwaway verification DBs only).
- Q-5/Q-8/Q-10/TD-2 ("Before B4") defaults in force; none block B4-1…B4-7.
- ADR-017…019 remain Proposed — nothing in this PR depends on them.

## Open items

- Confirm GitHub Actions green for head commit `4a36a21` before merging.
- Merge to `main` requires owner approval (merge commit only — no squash/rebase).
- Post-merge branch cleanup: delete `fix/plt-032-failclosed`, `fix/d14-inert-by-default`, `feat/b4-hardening` after ancestor check; push `wip/b3-snapshot-2026-12-19` to origin expecting SHA `aed3c94d4e87deb485a631f76c22f306799628c`.
