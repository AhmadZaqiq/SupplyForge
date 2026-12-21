## Traceability matrix v1 (NFR-051)

### What changed
- Added `docs/TRACEABILITY.md`: full P1 requirement → status mapping (IMPLEMENTED+TESTED / IMPLEMENTED-NO-TEST / MISSING / BLOCKED) with file:line evidence and test names, plus a gap summary ordered by risk (stock correctness, security, money).
- Refreshed `docs/HANDOFF.md` §2 with autopilot state, gate numbers, B3-blocked note, and next actions.

### What is NOT included
- No code changes, no schema changes, no migrations.
- No gap closure (IMPLEMENTED-NO-TEST / MISSING items) — that is the next slice (highest-risk first).
- B3 Reporting increments — BLOCKED pending B3 owner decisions D1–D11 (no recommended defaults in the decision sheet).

### Tests
- None added in this slice (docs only). Test names carrying requirement IDs are cited as evidence in the matrix.

### Rollout / config notes
- None (documentation only).

### Requirement IDs
NFR-051 (traceability IDs in test names); all P1 IDs referenced in the matrix.