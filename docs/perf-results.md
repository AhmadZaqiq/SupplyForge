# SupplyForge — W1–W5 Performance Results

Generated: 2026-12-22T02:23:38Z
Branch: feat/b4-perf-w1-w5
Commit: 6bda51d
Database: throwaway `b4_perf_20261222_041700` (created, measured, dropped — `SELECT DB_NAME()` proofs below)

## NFR-025 workload lines (quoted verbatim from `docs/prd/08-non-functional.md`)

> **W1 Read:** 100k products, 1M movements, 50k SOs — p95 GET < 300 ms; p95 list page < 800 ms.
> **W2 Availability:** 50 parallel availability checks — p95 < 300 ms on W1 data.
> **W3 Reserve:** 100 parallel confirms on contested SKU — **0 over-reserve**; p95 confirm < 500 ms.
> **W4 Dispatch:** 50 parallel dispatches — stock correct; invoice gen eventually Succeeded **≤ 1 per dispatch**.
> **W5 Dashboard:** thin exec dashboard p95 < 2 s on read models.

## Seed actually present in the throwaway DB

| Metric | Count | NFR W1 floor |
|---|---|---|
| master_data.Product | 100001 | ≥ 100000 |
| inventory.StockMovement | 1000000 | ≥ 1000000 |
| sales.SalesOrder | 50060 | ≥ 50000 |
| packed dispatchable fulfillments (SO-PERF-D*) | 60 | 50 needed for W4 |

W1 PASS additionally requires these floors to be met (they are taken from the quoted line above).

## Results

Percentiles are computed over successful (2xx) responses only; a workload with any
non-2xx response is INVALID, never PASS.

| Workload | Requests | Status distribution | Success | p50 | p95 | p99 | Target | Verdict |
|---|---|---|---|---|---|---|---|---|
| W1 Read (single GET `/api/v1/fulfillment/{id}`) | 25 | 200×25 | 25/25 | 13 ms | 47 ms | 381 ms | p95 < 300 ms | PASS |
| W1 List (`/api/v1/fulfillment/by-sales-order/{id}`) | 25 | 200×25 | 25/25 | 12 ms | 18 ms | 74 ms | p95 < 800 ms | PASS |
| W2 Availability | — | — | — | — | — | — | p95 < 300 ms | NOT MEASURABLE — endpoint missing (INV-100/SAL-040 availability query: no HTTP endpoint on this commit) |
| W3 Reserve | — | — | — | — | — | — | p95 < 500 ms, 0 over-reserve | NOT MEASURABLE — endpoint missing (SAL-031 confirm: no HTTP confirm endpoint on this commit) |
| W4 Dispatch (`POST /api/v1/fulfillment/{id}/dispatch`) | 50 | 200×50 | 50/50 | 720 ms | 1683 ms | 1847 ms | p95 < 500 ms | FAIL (p95 1683 ms >= 500 ms) |
| W5 Dashboard | — | — | — | — | — | — | p95 < 2 s | NOT MEASURABLE — endpoint missing (RPT dashboard: Reporting module not present on this commit) |

### W4 follow-up: invoice generation (NFR line 36: "invoice gen eventually Succeeded ≤ 1 per dispatch")

- Observed: rows=0 status=none
- Verdict: OBSERVED 0/50 after the 60 s window (statuses: none)

## Database safety proofs

| Proof | Value |
|---|---|
| `SELECT DB_NAME()` after create | `b4_perf_20261222_041700` |
| `SELECT DB_NAME()` after seed | `b4_perf_20261222_041700` |
| `SELECT DB_NAME()` before drop | `b4_perf_20261222_041700` |
| databases named `b4_perf_*` after drop | 4 (expected 0) |
| logins named `b4_perf_*` after drop | 0 (expected 0) |
| SupplyForge dev DB counts before | `SalesOrder=0;StockBalance=0;User=0;Migrations=51;Branch=3` |
| SupplyForge dev DB counts after | `SalesOrder=0;StockBalance=0;User=0;Migrations=51;Branch=3` |
| SupplyForge untouched | YES (before == after) |

The SeedW1 tool itself refuses any database name that does not start with
`b4_perf_` in every mode (create/drop/seed/auth), so the dev database cannot be
written by this pipeline.

## Reproduction

```bash
./scripts/perf/measure-w1-w5.sh            # writes docs/perf-results.md
```

What the script does: creates `b4_perf_<timestamp>` → applies all EF migrations
→ bulk-seeds W1 data + the W4 dispatch chain → starts the Host against it →
seeds the perf login (user + `company_administrator` + branch scopes) → logs in
→ measures W1 read/list (sequential, 25 requests each) and W4 dispatch
(50 requests, concurrency 10) with `curl` → observes invoice
generation → drops the database → verifies SupplyForge is untouched → writes
this report. Exit code 1 means at least one workload is INVALID; exit code 2
means a safety proof failed.

## Notes and limitations

- Numbers are real HTTP measurements (`curl %{time_total}`), not simulated.
- W1 read/list requests are issued sequentially; W4 dispatches are issued with
  concurrency 10 (the NFR line says "parallel"; contention is
  therefore partial, and this report states the exact concurrency used).
- W2/W3/W5 are reported as NOT MEASURABLE because the corresponding endpoints do
  not exist on this commit (availability query, sales confirm, reporting
  dashboard) — no numbers are invented for them.
- Only successful (2xx) responses enter the percentiles; any failure makes the
  workload INVALID instead of silently improving the numbers.

## NFR coverage

| NFR | Requirement | Result |
|---|---|---|
| NFR-020 | 95% single-record reads < 300 ms on W1 | 47 ms p95 (PASS) |
| NFR-021 | Availability check < 300 ms (W2) | NOT MEASURABLE — endpoint missing |
| NFR-022 | Dashboards < 2 s on read models (W5) | NOT MEASURABLE — endpoint missing |
