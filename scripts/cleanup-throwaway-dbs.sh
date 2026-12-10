#!/usr/bin/env bash
# cleanup-throwaway-dbs.sh — list (dry-run) or drop leaked test databases.
#
# Matches ONLY the real throwaway naming pattern produced by
# ThrowawayDatabase.NewName in tests/*/ThrowawayDatabase.cs:
#     SupplyForge_<prefix>_<32 lowercase hex guid>
# (e.g. SupplyForge_Finance_2ca0a861c5644387a80d84e08536d59d).
# The shared development database is named exactly "SupplyForge" and can
# never match. Dry-run by default; pass --apply to drop. Refuses to run
# when more than 500 databases match (something is wrong beyond leaks).
#
# Connection: docker exec into the supplyforge-sqlserver container,
# falling back to a host sqlcmd. Password from SF_SA_PASSWORD
# (default mirrors the ThrowawayDatabase.cs local-dev default).
set -euo pipefail

MODE="dry-run"
case "${1:-}" in
    "" ) ;;
    --apply) MODE="apply" ;;
    -h|--help)
        echo "Usage: scripts/cleanup-throwaway-dbs.sh [--apply]"
        echo "  (no args)  dry-run: list matching throwaway databases and the count"
        echo "  --apply    drop every matching database (owner-run only)"
        exit 0 ;;
    *) echo "unknown argument: $1 (expected --apply or no argument)" >&2; exit 1 ;;
esac

SA_PASSWORD="${SF_SA_PASSWORD:-SupplyForge_Dev_2026!}"
CONTAINER="supplyforge-sqlserver"
SQLCMD_IN_CONTAINER="/opt/mssql-tools18/bin/sqlcmd"

run_sql() {
    local sql="$1"
    if docker exec "$CONTAINER" test -x "$SQLCMD_IN_CONTAINER" 2>/dev/null; then
        docker exec "$CONTAINER" "$SQLCMD_IN_CONTAINER" \
            -S localhost -U sa -P "$SA_PASSWORD" -C -h -1 -W -Q "$sql"
    elif command -v sqlcmd >/dev/null 2>&1; then
        sqlcmd -S localhost,1433 -U sa -P "$SA_PASSWORD" -h -1 -W -Q "$sql"
    else
        echo "error: no sqlcmd available (container $CONTAINER or host sqlcmd required)" >&2
        exit 1
    fi
}

# Candidate names from the server; the strict regex filter runs shell-side
# so nothing outside SupplyForge_<prefix>_<32 hex> can ever be listed/dropped.
NAMES=$(run_sql "SET NOCOUNT ON; SELECT name FROM sys.databases WHERE name LIKE 'SupplyForge\_%' ESCAPE '\';" \
    | tr -d '\r' | grep -E '^SupplyForge_[A-Za-z0-9]+_[0-9a-f]{32}$' || true)

if [ -z "$NAMES" ]; then
    echo "No leaked throwaway databases matched (mode: $MODE)."
    echo "COUNT=0"
    exit 0
fi

COUNT=$(printf '%s\n' "$NAMES" | wc -l)
echo "Matching throwaway databases: $COUNT (mode: $MODE)"
printf '%s\n' "$NAMES"

if [ "$COUNT" -gt 500 ]; then
    echo "REFUSING to run: $COUNT > 500 matches. Investigate before cleanup." >&2
    exit 1
fi

if [ "$MODE" = "dry-run" ]; then
    echo "COUNT=$COUNT"
    echo "Dry-run only — nothing dropped. Re-run with --apply to drop these databases."
    exit 0
fi

# --apply: owner explicitly requested the drops above.
for db in $NAMES; do
    run_sql "ALTER DATABASE [$db] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$db];" >/dev/null
    echo "dropped: $db"
done
echo "COUNT=$COUNT"
echo "Dropped $COUNT throwaway database(s)."
