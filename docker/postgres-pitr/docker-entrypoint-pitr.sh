#!/usr/bin/env bash
set -euo pipefail

# Render /etc/pgbackrest/pgbackrest.conf from environment variables when PITR is enabled.
# Secrets are written with umask 077 so the file is never world-readable (no TOCTOU chmod window).
if [ "${PITR_ENABLED:-false}" = "true" ]; then
    : "${PGBACKREST_REPO1_S3_BUCKET:?PGBACKREST_REPO1_S3_BUCKET is required when PITR_ENABLED=true}"
    : "${PGBACKREST_REPO1_S3_ENDPOINT:?PGBACKREST_REPO1_S3_ENDPOINT is required when PITR_ENABLED=true}"
    : "${PGBACKREST_REPO1_S3_KEY:?PGBACKREST_REPO1_S3_KEY is required when PITR_ENABLED=true}"
    : "${PGBACKREST_REPO1_S3_KEY_SECRET:?PGBACKREST_REPO1_S3_KEY_SECRET is required when PITR_ENABLED=true}"

    STANZA="${PGBACKREST_STANZA:-omnihub}"
    REPO_PATH="${PGBACKREST_REPO1_PATH:-/pgbackrest}"
    S3_REGION="${PGBACKREST_REPO1_S3_REGION:-auto}"
    S3_URI_STYLE="${PGBACKREST_REPO1_S3_URI_STYLE:-path}"
    STORAGE_VERIFY_TLS="${PGBACKREST_REPO1_STORAGE_VERIFY_TLS:-y}"
    RETENTION_FULL="${PGBACKREST_REPO1_RETENTION_FULL:-14}"
    RETENTION_DIFF="${PGBACKREST_REPO1_RETENTION_DIFF:-7}"
    CIPHER_TYPE="${PGBACKREST_REPO1_CIPHER_TYPE:-aes-256-cbc}"
    QUEUE_MAX="${PGBACKREST_ARCHIVE_PUSH_QUEUE_MAX:-4GiB}"

    (
        umask 077
        cat > /etc/pgbackrest/pgbackrest.conf <<EOF
[global]
repo1-type=s3
repo1-path=${REPO_PATH}
repo1-s3-bucket=${PGBACKREST_REPO1_S3_BUCKET}
repo1-s3-endpoint=${PGBACKREST_REPO1_S3_ENDPOINT}
repo1-s3-region=${S3_REGION}
repo1-s3-uri-style=${S3_URI_STYLE}
repo1-storage-verify-tls=${STORAGE_VERIFY_TLS}
repo1-s3-key=${PGBACKREST_REPO1_S3_KEY}
repo1-s3-key-secret=${PGBACKREST_REPO1_S3_KEY_SECRET}
repo1-retention-full=${RETENTION_FULL}
repo1-retention-diff=${RETENTION_DIFF}
process-max=${PGBACKREST_PROCESS_MAX:-2}
log-level-console=info
log-level-file=detail
start-fast=y
archive-async=y
archive-push-queue-max=${QUEUE_MAX}
spool-path=/var/spool/pgbackrest
EOF

        if [ -n "${PGBACKREST_REPO1_STORAGE_PORT:-}" ]; then
            echo "repo1-storage-port=${PGBACKREST_REPO1_STORAGE_PORT}" >> /etc/pgbackrest/pgbackrest.conf
        fi

        if [ "${CIPHER_TYPE}" != "none" ]; then
            : "${PGBACKREST_REPO1_CIPHER_PASS:?PGBACKREST_REPO1_CIPHER_PASS is required unless PGBACKREST_REPO1_CIPHER_TYPE=none}"
            {
                echo "repo1-cipher-type=${CIPHER_TYPE}"
                echo "repo1-cipher-pass=${PGBACKREST_REPO1_CIPHER_PASS}"
            } >> /etc/pgbackrest/pgbackrest.conf
        fi

        cat >> /etc/pgbackrest/pgbackrest.conf <<EOF

[${STANZA}]
pg1-path=${PGDATA:-/var/lib/postgresql/data}
pg1-user=${POSTGRES_USER:-postgres}
pg1-database=${POSTGRES_DB:-postgres}
EOF
    )

    chown postgres:postgres /etc/pgbackrest/pgbackrest.conf
    chmod 600 /etc/pgbackrest/pgbackrest.conf

    # Derive archive_mode and archive_command directly from PITR_ENABLED so config can never drift.
    if [ "${1:-}" = "postgres" ]; then
        set -- "$@" \
            -c "archive_mode=on" \
            -c "archive_command=pgbackrest --stanza=${STANZA} archive-push %p" \
            -c "archive_timeout=300"
    fi
elif [ "${1:-}" = "postgres" ]; then
    set -- "$@" -c "archive_mode=off"
fi

exec /usr/local/bin/docker-entrypoint.sh "$@"
