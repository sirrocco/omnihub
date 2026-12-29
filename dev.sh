#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$ROOT_DIR"

WITH_DEMO=false
NO_BUILD=false
STOP_ONLY=false

for arg in "$@"; do
  case "$arg" in
    --with-demo) WITH_DEMO=true ;;
    --no-build)  NO_BUILD=true ;;
    --stop)      STOP_ONLY=true ;;
    -h|--help)
      cat <<'EOF'
Usage: ./dev.sh [options]

Starts the full OmniHub local development stack with one command:
  - Infrastructure: PostgreSQL 16, Valkey 8, Aspire Dashboard, pgAdmin
  - Backend:        OmniHub.Api (:5001), OmniHub.ConnectorWorker (:5002), OmniHub.EdgeProxy (:5000)
  - Frontend:       Angular SPA omnihub-web (:4200)

Options:
  --with-demo   Also start the optional Vendure demo storefront (:3000)
  --no-build    Skip `dotnet build` before starting backend services
  --stop        Stop running infrastructure containers and exit
  -h, --help    Show this help message
EOF
      exit 0
      ;;
    *)
      echo "Unknown option: $arg (use --help for usage)" >&2
      exit 1
      ;;
  esac
done

# Detect container runtime (Podman preferred on macOS, fallback to Docker)
if command -v podman >/dev/null 2>&1; then
  CONTAINER_CLI="podman"
elif command -v docker >/dev/null 2>&1; then
  CONTAINER_CLI="docker"
else
  echo "Error: Neither 'podman' nor 'docker' was found on PATH." >&2
  exit 1
fi

if [[ "$STOP_ONLY" == "true" ]]; then
  echo "Stopping OmniHub infrastructure containers via $CONTAINER_CLI..."
  $CONTAINER_CLI stop omnihub-postgres omnihub-valkey omnihub-aspire-dashboard omnihub-pgadmin omnihub-vendure-demo 2>/dev/null || true
  echo "Done."
  exit 0
fi

# Colors for prefixed logs
C_RESET=$'\033[0m'
C_API=$'\033[36m'
C_WRK=$'\033[33m'
C_EDG=$'\033[35m'
C_WEB=$'\033[32m'

PIDS=()

cleanup() {
  echo ""
  echo "Shutting down OmniHub local services..."
  for pid in "${PIDS[@]:-}"; do
    if kill -0 "$pid" 2>/dev/null; then
      kill "$pid" 2>/dev/null || true
    fi
  done
  wait 2>/dev/null || true
  echo "All local app processes stopped. (Infrastructure containers left running; use './dev.sh --stop' to stop them.)"
}
trap cleanup INT TERM EXIT

prefix_logs() {
  local label="$1"
  local color="$2"
  while IFS= read -r line; do
    printf "%s[%s]%s %s\n" "$color" "$label" "$C_RESET" "$line"
  done
}

echo "==> 1/4 Starting infrastructure containers ($CONTAINER_CLI)..."
BASE_CONTAINERS=(omnihub-postgres omnihub-valkey omnihub-aspire-dashboard omnihub-pgadmin)
ALL_EXIST=true
for c in "${BASE_CONTAINERS[@]}"; do
  if ! $CONTAINER_CLI container exists "$c" 2>/dev/null && ! $CONTAINER_CLI inspect "$c" >/dev/null 2>&1; then
    ALL_EXIST=false
    break
  fi
done

if [[ "$ALL_EXIST" == "true" && "$WITH_DEMO" == "false" ]]; then
  $CONTAINER_CLI start "${BASE_CONTAINERS[@]}" >/dev/null
else
  if [[ "$WITH_DEMO" == "true" ]]; then
    $CONTAINER_CLI compose --profile demo up -d --build
  else
    $CONTAINER_CLI compose up -d
  fi
fi

echo "==> Waiting for PostgreSQL (localhost:5432)..."
for _ in $(seq 1 30); do
  if $CONTAINER_CLI exec omnihub-postgres pg_isready -U omnihub -d omnihub >/dev/null 2>&1; then
    break
  fi
  sleep 1
done

if [[ "$NO_BUILD" == "false" ]]; then
  echo "==> 2/4 Building .NET solution..."
  dotnet build OmniHub.slnx -v minimal --nologo
else
  echo "==> 2/4 Skipping .NET build (--no-build)"
fi

echo "==> 3/4 Starting backend services & Angular SPA..."

# 1. OmniHub.Api (:5001)
(
  ASPNETCORE_ENVIRONMENT=Development \
  Database__AutoMigrate=true \
  OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4317 \
  dotnet run --no-build --project src/Host/OmniHub.Api --urls https://localhost:5001 2>&1 \
  | prefix_logs "API   " "$C_API"
) &
PIDS+=($!)

# Wait briefly for API to listen before worker starts polling
for _ in $(seq 1 30); do
  if curl -sk https://localhost:5001/health >/dev/null 2>&1; then
    break
  fi
  sleep 0.5
done

# 2. OmniHub.ConnectorWorker (:5002)
(
  ASPNETCORE_ENVIRONMENT=Development \
  CoreApi__BaseUrl=https://localhost:5001/ \
  CoreApi__WorkerApiKey=dev-local-worker-api-key-replace-in-prod \
  OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4317 \
  dotnet run --no-build --project src/Host/OmniHub.ConnectorWorker --urls http://localhost:5002 2>&1 \
  | prefix_logs "WORKER" "$C_WRK"
) &
PIDS+=($!)

# 3. OmniHub.EdgeProxy (:5000)
(
  ASPNETCORE_ENVIRONMENT=Development \
  Security__EdgeSigningKey=dev-local-edge-signing-key-replace-in-prod \
  Security__ControlPlaneAdminKey=dev-local-admin-key-replace-in-prod \
  OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4317 \
  dotnet run --no-build --project src/Host/OmniHub.EdgeProxy --urls https://localhost:5000 2>&1 \
  | prefix_logs "EDGE  " "$C_EDG"
) &
PIDS+=($!)

# Idempotently seed local dev workspace ('myshop') + Platform Admin user (dev-only, never in Production code)
DEV_ADMIN_KEY="dev-local-admin-key-replace-in-prod"
DEV_TENANT_SLUG="myshop"
DEV_ADMIN_EMAIL="admin@omnihub.local"
DEV_ADMIN_PASS="OmniHubDev!2026"

TENANT_JSON=$(curl -sk -H "X-OmniHub-Admin-Key: ${DEV_ADMIN_KEY}" \
  "https://localhost:5001/api/tenants/by-slug/${DEV_TENANT_SLUG}" 2>/dev/null || true)

if [[ -z "$TENANT_JSON" || "$TENANT_JSON" != *"tenantId"* ]]; then
  TENANT_JSON=$(curl -sk -X POST -H "Content-Type: application/json" -H "X-OmniHub-Admin-Key: ${DEV_ADMIN_KEY}" \
    -d "{\"slug\":\"${DEV_TENANT_SLUG}\",\"name\":\"My Demo Shop\"}" \
    "https://localhost:5001/api/tenants" 2>/dev/null || true)
fi

DEV_TENANT_ID=$(printf '%s' "$TENANT_JSON" | sed -n 's/.*"value":"\([0-9a-fA-F-]*\)".*/\1/p')
if [[ -z "$DEV_TENANT_ID" ]]; then
  DEV_TENANT_ID=$(printf '%s' "$TENANT_JSON" | sed -n 's/.*"tenantId":"\([0-9a-fA-F-]*\)".*/\1/p')
fi

if [[ -n "$DEV_TENANT_ID" ]]; then
  curl -sk -X POST -H "Content-Type: application/json" -H "X-OmniHub-Admin-Key: ${DEV_ADMIN_KEY}" \
    -d "{\"email\":\"${DEV_ADMIN_EMAIL}\",\"displayName\":\"Local Admin\",\"password\":\"${DEV_ADMIN_PASS}\",\"role\":\"Admin\",\"isPlatformAdmin\":true,\"mustChangePassword\":false}" \
    "https://localhost:5001/api/tenants/${DEV_TENANT_ID}/members" >/dev/null 2>&1 || true
fi

# 4. Angular SPA (:4200) — use mkcert HTTPS automatically when .certs/localhost.pem is present
WEB_ARGS=(--proxy-config proxy.conf.json --allowed-hosts .localhost)
WEB_SCHEME="http"
if [[ -f "$ROOT_DIR/.certs/localhost.pem" && -f "$ROOT_DIR/.certs/localhost-key.pem" ]]; then
  WEB_ARGS+=(--ssl --ssl-cert "$ROOT_DIR/.certs/localhost.pem" --ssl-key "$ROOT_DIR/.certs/localhost-key.pem")
  WEB_SCHEME="https"
fi

(
  npm --prefix src/Web/omnihub-web run start -- "${WEB_ARGS[@]}" 2>&1 \
  | prefix_logs "WEB   " "$C_WEB"
) &
PIDS+=($!)

cat <<EOF

==> 4/4 OmniHub local stack starting! Press Ctrl+C to stop all app processes.

  Angular SPA:        ${WEB_SCHEME}://myshop.localhost:4200  (sign in with ${DEV_ADMIN_EMAIL} / ${DEV_ADMIN_PASS})
  OmniHub.Api:        https://localhost:5001 (Scalar docs: https://localhost:5001/scalar/v1)
  OmniHub.EdgeProxy:  https://localhost:5000
  ConnectorWorker:    http://localhost:5002
  Aspire Dashboard:   https://localhost:18888
  pgAdmin 4:          http://localhost:5050
  Architecture Map:   docs/architecture-explorer.html
EOF

if [[ "$WITH_DEMO" == "true" ]]; then
  echo "  Vendure Demo:       http://localhost:3000/admin-api"
fi
echo ""

wait
