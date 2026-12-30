#!/usr/bin/env bash
set -euo pipefail

# OmniHub PostgreSQL PITR Backup Helper (pgBackRest -> Cloudflare R2 / S3)
# Usage:
#   ./scripts/ops/pg-backup.sh init    # First-time stanza creation + check + initial full backup
#   ./scripts/ops/pg-backup.sh full    # Full base backup
#   ./scripts/ops/pg-backup.sh diff    # Differential backup (recommended daily)
#   ./scripts/ops/pg-backup.sh incr    # Incremental backup
#   ./scripts/ops/pg-backup.sh check   # Verify WAL archiving & repository health
#   ./scripts/ops/pg-backup.sh info    # Show backup inventory & WAL timeline

ACTION="${1:-diff}"
CONTAINER_NAME="${PG_CONTAINER_NAME:-omnihub-postgres}"
STANZA="${PGBACKREST_STANZA:-omnihub}"

if [ -n "${CONTAINER_RUNTIME:-}" ]; then
    RT="${CONTAINER_RUNTIME}"
elif command -v docker >/dev/null 2>&1; then
    RT="docker"
elif command -v podman >/dev/null 2>&1; then
    RT="podman"
else
    echo "ERROR: Neither docker nor podman found in PATH." >&2
    exit 1
fi

run_pgbackrest() {
    "${RT}" exec -u postgres "${CONTAINER_NAME}" pgbackrest --stanza="${STANZA}" "$@"
}

case "${ACTION}" in
    init)
        echo "==> Creating pgBackRest stanza '${STANZA}'..."
        run_pgbackrest stanza-create
        echo "==> Checking WAL archiving..."
        run_pgbackrest check
        echo "==> Running initial full base backup..."
        run_pgbackrest --type=full backup
        run_pgbackrest info
        ;;
    full|diff|incr)
        echo "==> Running pgBackRest '${ACTION}' backup for stanza '${STANZA}'..."
        run_pgbackrest --type="${ACTION}" backup
        run_pgbackrest info
        ;;
    check)
        run_pgbackrest check
        ;;
    info)
        run_pgbackrest info
        ;;
    *)
        echo "Usage: $0 {init|full|diff|incr|check|info}" >&2
        exit 2
        ;;
esac
