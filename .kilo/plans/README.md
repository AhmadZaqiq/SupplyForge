# SupplyForge — Plan Lifecycle Documentation

**Purpose:** Document the lifecycle and organization of plans in `.kilo/plans/`.

## Plan States

| State | Description | Files |
|-------|-------------|-------|
| **Active** | Current plan being executed or awaiting approval | At most 1 |
| **Superseded** | Replaced by a newer plan; kept for reference | Marked in HANDOFF.md |
| **Archived** | Historical; no longer relevant | Moved to `docs/_archive/plans/` if needed |

## Current Plans

| File | State | Description |
|------|-------|-------------|
| `1795897320000-a1-12-pre-implementation-audit.md` | **Active** | A1-12 audit/implementation reference |
| `1795899000000-repository-cleanup-audit.md` | **Active** | Repository cleanup audit (referenced by HANDOFF.md) |
| `1795971773973-a1-investigation-four-items.md` | **Active** | Current cleanup scope document |
| `1795924928044-a1-12-batch-2-assessment.md` | **Uncertain** | Verify before archival |

## Archived Plans

Moved to `docs/_archive/plans/` on 2026-11-29 (Batch 5). See `.kilo/plans/README.md` archival process.

| File | Classification | Archived |
|------|----------------|----------|
| `1795541990951-a1-4-warehouses-locations.md` | Superseded | 2026-11-29 |
| `1795543141178-a1-4-warehouses-locations-plan.md` | Completed | 2026-11-29 |
| `1795543141178-knowledge-handoff-audit.md` | Completed | 2026-11-29 |
| `1795543141178-reconciliation-report.md` | Superseded | 2026-11-29 |
| `1795543141178-shared-workflow-protocol.md` | Completed | 2026-11-29 |
| `1795548582068-repository-organization-maintainability-audit.md` | Completed | 2026-11-29 |
| `1795561522586-handoff-disk-sync.md` | Completed | 2026-11-29 |
| `1795613726-a1-5-inventory-ledger.md` | Completed | 2026-11-29 |
| `1795613726-e1-jwt-claim-extraction-fix.md` | Completed | 2026-11-29 |
| `1795626609509-increment2-audit.md` | Completed | 2026-11-29 |
| `1795628543549-a1-6-wac-core-plan.md` | Completed | 2026-11-29 |
| `1795628543549-corrective-a1-5-inventory-plan.md` | Completed | 2026-11-29 |
| `1795646180803-a1-7-transfer-orchestration-plan.md` | Completed | 2026-11-29 |
| `1795653233452-a1-7-audit-findings.md` | Completed | 2026-11-29 |
| `1795897320000-a1-12-batch-4-assessment.md` | Completed | 2026-11-29 |
| `1795897320000-a1-12-batch-5-assessment.md` | Completed | 2026-11-29 |
| `1795897320000-a1-12-batch-5a-implementation.md` | Completed | 2026-11-29 |
| `1795919591155-batch-e-outbox-delivery-api.md` | Completed | 2026-11-29 |
| `1795920550359-batch-e-audit.md` | Completed | 2026-11-29 |
| `1795921100000-batch-e-finding1-correction.md` | Completed | 2026-11-29 |
| `1795924928044-inv-011-stock-reconciliation-plan.md` | Completed | 2026-11-29 |

## Naming Convention

`{timestamp}-{slug}.md` where timestamp is Unix epoch milliseconds.

## HANDOFF References

HANDOFF.md §2 explicitly references plan files by path (e.g., superseded plan). Do not delete or move plans without updating HANDOFF references.

## Git Tracking

Only `.kilo/plans/README.md` is tracked in Git; individual plan files are gitignored (`.gitignore` ignores `.kilo/`). Archived plans live under `docs/_archive/plans/` and are tracked. Fresh clones receive the README and archived plans but not active plan files. No staging or commit without explicit owner approval.

## Archival Process

When a plan is fully superseded and no longer referenced:
1. Verify no HANDOFF or documentation references remain
2. Move to `docs/_archive/plans/` (create if needed)
3. Update this README