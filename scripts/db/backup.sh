#!/usr/bin/env bash
#
# scripts/db/backup.sh
#
# BACKUP a SQL Server database WITH COMPRESSION, CHECKSUM, then RESTORE
# VERIFYONLY. The SA password is read from the SA_PASSWORD environment
# variable -- never hardcoded.
#
# Usage: backup.sh <database-name> [backup-file.bak]
#
set -euo pipefail

CONTAINER="${SUPPLYFORGE_SQL_CONTAINER:-supplyforge-sqlserver}"
SA_PASSWORD="${SA_PASSWORD:?SA_PASSWORD environment variable is required}"
DB_NAME="${1:?usage: backup.sh <database-name> [backup-file.bak]}"
BACKUP_FILE="${2:-/var/opt/mssql/data/${DB_NAME}_$(date +%Y%m%d%H%M%S).bak}"

SQLCMD=(/opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$SA_PASSWORD" -C)

echo "[backup] Backing up database '$DB_NAME' to '$BACKUP_FILE' on container '$CONTAINER'..."
docker exec "$CONTAINER" "${SQLCMD[@]}" \
    -Q "BACKUP DATABASE [$DB_NAME] TO DISK = N'$BACKUP_FILE' WITH COMPRESSION, CHECKSUM, INIT, STATS = 10;"

echo "[backup] Running RESTORE VERIFYONLY on '$BACKUP_FILE'..."
docker exec "$CONTAINER" "${SQLCMD[@]}" \
    -Q "RESTORE VERIFYONLY FROM DISK = N'$BACKUP_FILE' WITH CHECKSUM;"

echo "[backup] OK: verified backup at $BACKUP_FILE"
