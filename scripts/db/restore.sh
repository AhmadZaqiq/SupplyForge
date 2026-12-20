#!/usr/bin/env bash
#
# scripts/db/restore.sh
#
# Restore a SQL Server backup to a NEW database by default. Refuses to
# overwrite an existing database unless --force-overwrite is supplied.
# The SA password is read from the SA_PASSWORD environment variable -- never
# hardcoded.
#
# Usage: restore.sh --backup-file <file.bak> [--new-name <db>] [--force-overwrite]
#
set -euo pipefail

CONTAINER="${SUPPLYFORGE_SQL_CONTAINER:-supplyforge-sqlserver}"
SA_PASSWORD="${SA_PASSWORD:?SA_PASSWORD environment variable is required}"

FORCE_OVERWRITE=0
BACKUP_FILE=""
NEW_DB_NAME=""

while [ $# -gt 0 ]; do
    case "$1" in
        --force-overwrite) FORCE_OVERWRITE=1; shift ;;
        --backup-file) BACKUP_FILE="$2"; shift 2 ;;
        --new-name) NEW_DB_NAME="$2"; shift 2 ;;
        --help|-h)
            echo "Usage: restore.sh --backup-file <file.bak> [--new-name <db>] [--force-overwrite]"
            exit 0 ;;
        *) echo "Unknown argument: $1" >&2; exit 1 ;;
    esac
done

if [ -z "$BACKUP_FILE" ]; then
    echo "usage: restore.sh --backup-file <file.bak> [--new-name <db>] [--force-overwrite]" >&2
    exit 1
fi

if [ -z "$NEW_DB_NAME" ]; then
    NEW_DB_NAME="restored_$(date +%Y%m%d%H%M%S)"
fi

SQLCMD=(/opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$SA_PASSWORD" -C)

# Refuse to overwrite an existing database unless --force-overwrite.
EXISTS=$(docker exec "$CONTAINER" "${SQLCMD[@]}" -Q \
    "SELECT CASE WHEN DB_ID(N'$NEW_DB_NAME') IS NULL THEN 0 ELSE 1 END;" -h -1)
EXISTS="${EXISTS//[[:space:]]/}"
if [ "$EXISTS" = "1" ] && [ "$FORCE_OVERWRITE" = "0" ]; then
    echo "restore: database '$NEW_DB_NAME' already exists. Use --force-overwrite to replace it." >&2
    exit 1
fi

# Resolve logical file names from the backup (Type D = data, L = log).
# FILELISTONLY pads fields with trailing spaces; trim and match type prefix.
DATA_LOGICAL=$(docker exec "$CONTAINER" "${SQLCMD[@]}" -Q \
    "RESTORE FILELISTONLY FROM DISK = N'$BACKUP_FILE';" -h -1 -s "," \
    | awk -F, '$3 ~ /^D/ {gsub(/[[:space:]]+$/,"",$1); print $1; exit}' | tr -d '\r')
LOG_LOGICAL=$(docker exec "$CONTAINER" "${SQLCMD[@]}" -Q \
    "RESTORE FILELISTONLY FROM DISK = N'$BACKUP_FILE';" -h -1 -s "," \
    | awk -F, '$3 ~ /^L/ {gsub(/[[:space:]]+$/,"",$1); print $1; exit}' | tr -d '\r')

if [ -z "$DATA_LOGICAL" ] || [ -z "$LOG_LOGICAL" ]; then
    echo "restore: could not determine logical file names from backup '$BACKUP_FILE'" >&2
    exit 1
fi

if [ "$FORCE_OVERWRITE" = "1" ]; then
    RESTORE_SQL="RESTORE DATABASE [$NEW_DB_NAME] FROM DISK = N'$BACKUP_FILE' WITH MOVE N'$DATA_LOGICAL' TO N'/var/opt/mssql/data/${NEW_DB_NAME}.mdf', MOVE N'$LOG_LOGICAL' TO N'/var/opt/mssql/data/${NEW_DB_NAME}_log.ldf', REPLACE, RECOVERY, STATS = 10;"
else
    RESTORE_SQL="RESTORE DATABASE [$NEW_DB_NAME] FROM DISK = N'$BACKUP_FILE' WITH MOVE N'$DATA_LOGICAL' TO N'/var/opt/mssql/data/${NEW_DB_NAME}.mdf', MOVE N'$LOG_LOGICAL' TO N'/var/opt/mssql/data/${NEW_DB_NAME}_log.ldf', RECOVERY, STATS = 10;"
fi

echo "[restore] Restoring '$BACKUP_FILE' to new database '$NEW_DB_NAME' on '$CONTAINER'..."
docker exec "$CONTAINER" "${SQLCMD[@]}" -Q "$RESTORE_SQL"

echo "[restore] OK: database '$NEW_DB_NAME' restored."
