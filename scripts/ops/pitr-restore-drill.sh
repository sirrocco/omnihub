#!/usr/bin/env bash
set -euo pipefail

# OmniHub PostgreSQL PITR Backup & Restore Drill
# Proves:
#   1. Continuous WAL archiving + AES-256 encrypted pgBackRest backups to S3/R2
#   2. True Point-In-Time Recovery (restoring to timestamp T1 prior to an accidental post-T1 mutation)
#   3. ADR-002 Inventory Ledger Parity: SUM(on_hand_delta) == on_hand_qty and SUM(reserved_delta) == reserved_qty
#
# Usage:
#   ./scripts/ops/pitr-restore-drill.sh --local
#   ./scripts/ops/pitr-restore-drill.sh --from-env .env.prod

MODE="${1:---local}"
ENV_FILE="${2:-}"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/../.." && pwd)"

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

DRILL_ID="pitr-drill-$$"
DRILL_NET="omnihub-${DRILL_ID}-net"
S3_CTR="omnihub-${DRILL_ID}-s3"
SRC_PG_CTR="omnihub-${DRILL_ID}-src-pg"
RESTORE_PG_CTR="omnihub-${DRILL_ID}-restore-pg"
MIGRATE_CTR="omnihub-${DRILL_ID}-migrate"

cleanup() {
    local exit_code=$?
    set +e
    if [ "${exit_code}" -ne 0 ]; then
        echo "--- Restore container logs (on failure) ---" >&2
        "${RT}" logs "${RESTORE_PG_CTR}" 2>&1 | tail -n 50 >&2 || true
    fi
    "${RT}" rm -f "${MIGRATE_CTR}" "${RESTORE_PG_CTR}" "${SRC_PG_CTR}" "${S3_CTR}" >/dev/null 2>&1
    "${RT}" network rm "${DRILL_NET}" >/dev/null 2>&1
}
trap cleanup EXIT

wait_for_pg() {
    local ctr="$1"
    local user="$2"
    local db="$3"
    for _ in $(seq 1 40); do
        if "${RT}" exec -u postgres "${ctr}" pg_isready -U "${user}" -d "${db}" >/dev/null 2>&1; then
            return 0
        fi
        sleep 1
    done
    echo "ERROR: PostgreSQL in container '${ctr}' did not become ready in time." >&2
    "${RT}" logs "${ctr}" | tail -n 40 >&2 || true
    return 1
}

assert_ledger_parity() {
    local ctr="$1"
    local user="$2"
    local db="$3"

    local parity_sql="
        WITH ledger_totals AS (
            SELECT tenant_id, warehouse_id, sku_id,
                   COALESCE(SUM(on_hand_delta), 0) AS ledger_on_hand,
                   COALESCE(SUM(reserved_delta), 0) AS ledger_reserved
            FROM inventory_ledger
            GROUP BY tenant_id, warehouse_id, sku_id
        ),
        drift AS (
            SELECT COALESCE(b.tenant_id, l.tenant_id) AS tenant_id,
                   COALESCE(b.warehouse_id, l.warehouse_id) AS warehouse_id,
                   COALESCE(b.sku_id, l.sku_id) AS sku_id,
                   COALESCE(b.on_hand_qty, 0) AS balance_on_hand,
                   COALESCE(l.ledger_on_hand, 0) AS ledger_on_hand,
                   COALESCE(b.reserved_qty, 0) AS balance_reserved,
                   COALESCE(l.ledger_reserved, 0) AS ledger_reserved
            FROM inventory_balances b
            FULL OUTER JOIN ledger_totals l
              ON l.tenant_id = b.tenant_id
             AND l.warehouse_id = b.warehouse_id
             AND l.sku_id = b.sku_id
            WHERE COALESCE(b.on_hand_qty, 0) <> COALESCE(l.ledger_on_hand, 0)
               OR COALESCE(b.reserved_qty, 0) <> COALESCE(l.ledger_reserved, 0)
        )
        SELECT COUNT(*) FROM drift;
    "

    local drift_count
    drift_count="$("${RT}" exec -u postgres "${ctr}" psql -U "${user}" -d "${db}" -tAc "${parity_sql}")"
    if [ "${drift_count}" != "0" ]; then
        echo "FAIL: Ledger parity drift detected (${drift_count} mismatched SKU balances)!" >&2
        return 1
    fi
    echo "PASS: ADR-002 Ledger Parity verified — 0 drifted balances (SUM(on_hand_delta) == on_hand_qty)."
}

ensure_images() {
    if ! "${RT}" image inspect omnihub-postgres-pitr:16 >/dev/null 2>&1; then
        echo "==> Building omnihub-postgres-pitr:16..."
        "${RT}" build -f "${REPO_ROOT}/docker/postgres-pitr/Dockerfile" -t omnihub-postgres-pitr:16 "${REPO_ROOT}"
    fi
    if [ "${MODE}" = "--local" ] && ! "${RT}" image inspect omnihub-api:prod >/dev/null 2>&1; then
        echo "==> Building omnihub-api:prod (for schema migration)..."
        "${RT}" build -f "${REPO_ROOT}/src/Host/OmniHub.Api/Dockerfile" -t omnihub-api:prod "${REPO_ROOT}"
    fi
}

run_local_drill() {
    ensure_images

    local pg_user="omnihub"
    local pg_db="omnihub"
    local pg_pass="drill_pg_secret_password_12345"
    local s3_key="omnihubdrillkey"
    local s3_secret="omnihubdrillsecretkey12345"
    local s3_bucket="omnihub-pitr-drill"
    local cipher_pass="drill-aes256-cipher-passphrase-0123456789"

    echo "==> Creating ephemeral drill network (${DRILL_NET})..."
    "${RT}" network create "${DRILL_NET}" >/dev/null

    echo "==> Starting ephemeral S3-compatible RustFS store..."
    "${RT}" run -d --name "${S3_CTR}" --network "${DRILL_NET}" \
        -e RUSTFS_ACCESS_KEY="${s3_key}" \
        -e RUSTFS_SECRET_KEY="${s3_secret}" \
        -e RUSTFS_ADDRESS=":9000" \
        docker.io/rustfs/rustfs:latest \
        /data >/dev/null

    echo "==> Waiting for S3 store and creating bucket '${s3_bucket}'..."
    sleep 3
    "${RT}" exec "${S3_CTR}" sh -c "mkdir -p /data/${s3_bucket}"

    echo "==> Starting source PostgreSQL 16 + pgBackRest container..."
    export POSTGRES_PASSWORD="${pg_pass}"
    export PGBACKREST_REPO1_S3_KEY="${s3_key}"
    export PGBACKREST_REPO1_S3_KEY_SECRET="${s3_secret}"
    export PGBACKREST_REPO1_CIPHER_PASS="${cipher_pass}"

    "${RT}" run -d --name "${SRC_PG_CTR}" --network "${DRILL_NET}" \
        -e POSTGRES_DB="${pg_db}" \
        -e POSTGRES_USER="${pg_user}" \
        -e POSTGRES_PASSWORD \
        -e PITR_ENABLED="true" \
        -e PGBACKREST_STANZA="omnihub" \
        -e PGBACKREST_REPO1_PATH="/pgbackrest" \
        -e PGBACKREST_REPO1_S3_BUCKET="${s3_bucket}" \
        -e PGBACKREST_REPO1_S3_ENDPOINT="http://${S3_CTR}:9000" \
        -e PGBACKREST_REPO1_S3_REGION="us-east-1" \
        -e PGBACKREST_REPO1_S3_URI_STYLE="path" \
        -e PGBACKREST_REPO1_S3_KEY \
        -e PGBACKREST_REPO1_S3_KEY_SECRET \
        -e PGBACKREST_REPO1_STORAGE_VERIFY_TLS="n" \
        -e PGBACKREST_REPO1_CIPHER_TYPE="aes-256-cbc" \
        -e PGBACKREST_REPO1_CIPHER_PASS \
        omnihub-postgres-pitr:16 \
        postgres \
        -c wal_level=logical \
        -c max_replication_slots=10 \
        -c max_wal_senders=10 >/dev/null

    wait_for_pg "${SRC_PG_CTR}" "${pg_user}" "${pg_db}"

    echo "==> Running OmniHub DbUp migrations (--migrate-only)..."
    "${RT}" run --rm --name "${MIGRATE_CTR}" --network "${DRILL_NET}" \
        -e ASPNETCORE_ENVIRONMENT="Production" \
        -e Database__ControlPlaneConnectionString="Host=${SRC_PG_CTR};Port=5432;Database=${pg_db};Username=${pg_user};Password=${pg_pass}" \
        -e Database__Cells__shared-1="Host=${SRC_PG_CTR};Port=5432;Database=${pg_db};Username=${pg_user};Password=${pg_pass}" \
        omnihub-api:prod --migrate-only

    echo "==> Initializing pgBackRest stanza & taking encrypted full base backup..."
    "${RT}" exec -u postgres "${SRC_PG_CTR}" pgbackrest --stanza=omnihub stanza-create
    "${RT}" exec -u postgres "${SRC_PG_CTR}" pgbackrest --stanza=omnihub check
    "${RT}" exec -u postgres "${SRC_PG_CTR}" pgbackrest --stanza=omnihub --type=full backup
    # Ensure pre-disaster mutations land strictly after the backup stop second (pgBackRest uses 1s backup stop granularity).
    sleep 2

    echo "==> Seeding pre-disaster inventory ledger & balance rows (on_hand=100, reserved=15)..."
    local tenant_id="01950000-0000-7000-8000-000000000001"
    local wh_id="01950000-0000-7000-8000-000000000002"
    local sku_id="01950000-0000-7000-8000-000000000003"
    local ref_receive="01950000-0000-7000-8000-000000000010"
    local ref_reserve="01950000-0000-7000-8000-000000000011"

    "${RT}" exec -u postgres "${SRC_PG_CTR}" psql -U "${pg_user}" -d "${pg_db}" -v ON_ERROR_STOP=1 -c "
        BEGIN;
        INSERT INTO inventory_ledger (
            ledger_id, tenant_id, warehouse_id, sku_id, movement_type,
            on_hand_delta, reserved_delta, unit_cost, currency,
            reference_type, reference_id, idempotency_key
        ) VALUES
        ('01950000-0000-7000-8000-000000000101', '${tenant_id}', '${wh_id}', '${sku_id}', 'RECEIVE', 100, 0, 25.5000, 'RON', 'PO_RECEIPT', '${ref_receive}', 'pitr-drill-receive-1'),
        ('01950000-0000-7000-8000-000000000102', '${tenant_id}', '${wh_id}', '${sku_id}', 'RESERVE', 0, 15, NULL, NULL, 'ORDER', '${ref_reserve}', 'pitr-drill-reserve-1');

        INSERT INTO inventory_balances (tenant_id, warehouse_id, sku_id, on_hand_qty, reserved_qty, version)
        VALUES ('${tenant_id}', '${wh_id}', '${sku_id}', 100, 15, 2);
        COMMIT;
    " >/dev/null

    local target_time
    target_time="$("${RT}" exec -u postgres "${SRC_PG_CTR}" psql -U "${pg_user}" -d "${pg_db}" -tAc "SELECT to_char(clock_timestamp() AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI:SS.US+00')")"
    echo "==> Captured PITR recovery target timestamp T1: ${target_time}"
    sleep 2

    echo "==> Simulating post-T1 accidental disaster (DELETE FROM inventory_balances) & forcing WAL archive..."
    # Run DELETE and pg_switch_wal in separate transactions so the post-T1 DELETE commit is inside the archived WAL segment.
    "${RT}" exec -u postgres "${SRC_PG_CTR}" psql -U "${pg_user}" -d "${pg_db}" -v ON_ERROR_STOP=1 \
        -c "DELETE FROM inventory_balances WHERE tenant_id = '${tenant_id}';" \
        -c "SELECT pg_switch_wal();" >/dev/null

    # Wait briefly for async WAL archiver to push the switched segment to MinIO.
    sleep 3

    echo "==> Starting scratch restore container & performing PITR to T1 (${target_time})..."
    "${RT}" run -d --name "${RESTORE_PG_CTR}" --network "${DRILL_NET}" \
        -e PITR_ENABLED="true" \
        -e PGBACKREST_STANZA="omnihub" \
        -e PGBACKREST_REPO1_PATH="/pgbackrest" \
        -e PGBACKREST_REPO1_S3_BUCKET="${s3_bucket}" \
        -e PGBACKREST_REPO1_S3_ENDPOINT="http://${S3_CTR}:9000" \
        -e PGBACKREST_REPO1_S3_REGION="us-east-1" \
        -e PGBACKREST_REPO1_S3_URI_STYLE="path" \
        -e PGBACKREST_REPO1_S3_KEY \
        -e PGBACKREST_REPO1_S3_KEY_SECRET \
        -e PGBACKREST_REPO1_STORAGE_VERIFY_TLS="n" \
        -e PGBACKREST_REPO1_CIPHER_TYPE="aes-256-cbc" \
        -e PGBACKREST_REPO1_CIPHER_PASS \
        omnihub-postgres-pitr:16 \
        bash -ec "
            rm -rf /var/lib/postgresql/data/*
            chown -R postgres:postgres /var/lib/postgresql/data
            chmod 700 /var/lib/postgresql/data
            su - postgres -c \"pgbackrest --stanza=omnihub --type=time --target='${target_time}' --target-action=promote restore\"
            exec gosu postgres /usr/lib/postgresql/16/bin/postgres -D /var/lib/postgresql/data -c archive_mode=off
        " >/dev/null

    wait_for_pg "${RESTORE_PG_CTR}" "${pg_user}" "${pg_db}"

    echo "==> Waiting for PostgreSQL PITR recovery promotion..."
    local promoted="false"
    for _ in $(seq 1 30); do
        local in_recovery
        in_recovery="$("${RT}" exec -u postgres "${RESTORE_PG_CTR}" psql -U "${pg_user}" -d "${pg_db}" -tAc "SELECT pg_is_in_recovery()" 2>/dev/null || echo "t")"
        if [ "${in_recovery}" = "f" ]; then
            promoted="true"
            break
        fi
        sleep 1
    done
    if [ "${promoted}" != "true" ]; then
        echo "FAIL: Restored PostgreSQL did not exit recovery mode within timeout." >&2
        exit 1
    fi

    local restored_qty
    restored_qty="$("${RT}" exec -u postgres "${RESTORE_PG_CTR}" psql -U "${pg_user}" -d "${pg_db}" -tAc "SELECT on_hand_qty || ':' || reserved_qty FROM inventory_balances WHERE tenant_id = '${tenant_id}' AND sku_id = '${sku_id}'")"
    if [ "${restored_qty}" != "100:15" ]; then
        echo "FAIL: Expected restored balance '100:15' at T1, got '${restored_qty}'!" >&2
        exit 1
    fi
    echo "PASS: PITR time-travel verified — post-T1 deletion rolled back, balance restored to 100 on_hand / 15 reserved."

    assert_ledger_parity "${RESTORE_PG_CTR}" "${pg_user}" "${pg_db}"
    echo "==> PITR RESTORE DRILL SUCCEEDED!"
}

load_env_file_safely() {
    local file="$1"
    local line key val
    while IFS= read -r line || [ -n "${line}" ]; do
        # Skip blank lines and comments.
        [[ "${line}" =~ ^[[:space:]]*(#|$) ]] && continue
        if [[ "${line}" =~ ^[[:space:]]*([A-Za-z_][A-Za-z0-9_]*)=(.*)$ ]]; then
            key="${BASH_REMATCH[1]}"
            val="${BASH_REMATCH[2]}"
            # Strip optional matching single or double quotes without shell evaluation.
            if [[ "${val}" =~ ^\"(.*)\"$ ]] || [[ "${val}" =~ ^\'(.*)\'$ ]]; then
                val="${BASH_REMATCH[1]}"
            fi
            export "${key}=${val}"
        fi
    done < "${file}"
}

run_prod_env_drill() {
    if [ -z "${ENV_FILE}" ] || [ ! -f "${ENV_FILE}" ]; then
        echo "Usage: $0 --from-env /path/to/.env.prod" >&2
        exit 2
    fi

    ensure_images
    load_env_file_safely "${ENV_FILE}"

    local pg_user="${POSTGRES_USER:-omnihub}"
    local pg_db="${POSTGRES_DB:-omnihub}"
    local stanza="${PGBACKREST_STANZA:-omnihub}"

    echo "==> Restoring latest encrypted backup + all archived WAL from ${PGBACKREST_REPO1_S3_ENDPOINT}/${PGBACKREST_REPO1_S3_BUCKET} into scratch container..."
    # Pass secrets by variable name only (never =value on CLI) so host ps aux cannot observe credentials.
    "${RT}" run -d --name "${RESTORE_PG_CTR}" \
        -e PITR_ENABLED="true" \
        -e PGBACKREST_STANZA="${stanza}" \
        -e PGBACKREST_REPO1_PATH="${PGBACKREST_REPO1_PATH:-/pgbackrest}" \
        -e PGBACKREST_REPO1_S3_BUCKET \
        -e PGBACKREST_REPO1_S3_ENDPOINT \
        -e PGBACKREST_REPO1_S3_REGION="${PGBACKREST_REPO1_S3_REGION:-auto}" \
        -e PGBACKREST_REPO1_S3_URI_STYLE="${PGBACKREST_REPO1_S3_URI_STYLE:-path}" \
        -e PGBACKREST_REPO1_S3_KEY \
        -e PGBACKREST_REPO1_S3_KEY_SECRET \
        -e PGBACKREST_REPO1_STORAGE_VERIFY_TLS="${PGBACKREST_REPO1_STORAGE_VERIFY_TLS:-y}" \
        -e PGBACKREST_REPO1_CIPHER_TYPE="${PGBACKREST_REPO1_CIPHER_TYPE:-aes-256-cbc}" \
        -e PGBACKREST_REPO1_CIPHER_PASS \
        omnihub-postgres-pitr:16 \
        bash -ec "
            rm -rf /var/lib/postgresql/data/*
            chown -R postgres:postgres /var/lib/postgresql/data
            chmod 700 /var/lib/postgresql/data
            su - postgres -c \"pgbackrest --stanza=${stanza} --type=default --target-action=promote restore\"
            exec gosu postgres /usr/lib/postgresql/16/bin/postgres -D /var/lib/postgresql/data -c archive_mode=off
        " >/dev/null

    wait_for_pg "${RESTORE_PG_CTR}" "${pg_user}" "${pg_db}"

    local promoted="false"
    for _ in $(seq 1 60); do
        local in_recovery
        in_recovery="$("${RT}" exec -u postgres "${RESTORE_PG_CTR}" psql -U "${pg_user}" -d "${pg_db}" -tAc "SELECT pg_is_in_recovery()" 2>/dev/null || echo "t")"
        if [ "${in_recovery}" = "f" ]; then
            promoted="true"
            break
        fi
        sleep 1
    done
    if [ "${promoted}" != "true" ]; then
        echo "FAIL: Restored PostgreSQL did not exit recovery mode within timeout." >&2
        exit 1
    fi

    assert_ledger_parity "${RESTORE_PG_CTR}" "${pg_user}" "${pg_db}"
    echo "==> PRODUCTION R2 RESTORE DRILL SUCCEEDED!"
}

case "${MODE}" in
    --local)
        run_local_drill
        ;;
    --from-env)
        run_prod_env_drill
        ;;
    *)
        echo "Usage: $0 [--local | --from-env /path/to/.env.prod]" >&2
        exit 2
        ;;
esac
