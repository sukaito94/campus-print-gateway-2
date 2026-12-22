#!/usr/bin/env bash
set -euo pipefail

DB_PATH="${1:-/var/lib/campus-print-accounting/accounting.db}"
BACKUP_DIR="${2:-/var/backups/campus-print-accounting}"
RETENTION_DAYS="${RETENTION_DAYS:-30}"
CLI_BIN="${CLI_BIN:-campus-print-accounting}"

mkdir -p "${BACKUP_DIR}"
chmod 700 "${BACKUP_DIR}"

STAMP="$(date -u +%Y%m%dT%H%M%SZ)"
TARGET="${BACKUP_DIR}/accounting_${STAMP}.db"

"${CLI_BIN}" backup-db --db "${DB_PATH}" --output "${TARGET}"
chmod 600 "${TARGET}"

find "${BACKUP_DIR}" -maxdepth 1 -type f -name 'accounting_*.db' -mtime "+${RETENTION_DAYS}" -delete
