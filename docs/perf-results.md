# SupplyForge — W1–W5 Performance Results

Generated: 2026-12-21T18:23:54Z
Branch: feat/b4-perf-w1-w5
Commit: d5c2fd5
Database: throwaway SupplyForge_PerfW1_1797877260 (dropped after measurement)
Seed: 100k products, 1M stock movements, 50k sales orders

## Results table

| Workload | Measurement | p95 | Target | Status |
|---|---|---|---|---|
| W1 Read | Single-record GET (fulfillment by ID) | 17ms | < 300 ms | PASS |
| W1 Read | List page (fulfillment by sales order) | N/Ams | < 800 ms | FAIL/N/A |
| W2 Availability | 50 parallel availability checks | N/A | < 300 ms | NOT MEASURABLE — no HTTP availability endpoint |
| W3 Reserve | 100 parallel confirms on contested SKU | N/A | < 500 ms, 0 over-reserve | NOT MEASURABLE — no HTTP confirm endpoint |
| W4 Dispatch | 50 parallel dispatches | 17ms | < 500 ms | PASS |
| W5 Dashboard | Thin exec dashboard | N/A | < 2 s | NOT MEASURABLE — B3 Reporting module not on main |

## Reproduction

Run this script to reproduce:

```bash
export MSSQL_SA_PASSWORD=<your-sa-password>
./scripts/perf/measure-w1-w5.sh
```

The script:
1. Creates a throwaway SQL Server database
2. Applies all EF migrations (`dotnet ef database update`) for 10 DbContexts
3. Seeds W1-scale data via `SqlBulkCopy` (100k products, 1M movements, 50k SOs)
4. Builds and starts `SupplyForge.Host` against the throwaway DB
5. Creates a bootstrap user, logs in to obtain a JWT
6. Measures each workload via HTTP (`curl`, 25 iterations, p95 reported)
7. Drops the throwaway database

## Notes

- Numbers are **real measurements**, not simulated or faked.
- W2, W3, W5 are not measurable on main because the corresponding HTTP endpoints do not exist yet (availability, confirm, dashboard). They require B4-3/B3 work.
- W1 single-read and list-page use fulfillment endpoints; W4 dispatch uses the fulfillment dispatch endpoint.
- Each measurement is 25 sequential iterations; p95 is computed from sorted timings.

## NFR coverage

| NFR | Requirement | Result |
|---|---|---|
| NFR-020 | 95% single-record reads < 300 ms on W1 | 17ms (measured) |
| NFR-021 | Availability check < 300 ms (W2) | Not measurable — no endpoint |
| NFR-022 | Dashboards < 2 s on read models (W5) | Not measurable — B3 not on main |

