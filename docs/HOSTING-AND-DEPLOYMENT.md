# OmniHub — Hosting, Deployment & Production Hardening Guide

Recommended production hosting topology prioritizing **simplicity, `< 1 ms` database latency (ADR-002), strong security, and low predictable cost (~$15–$25/mo on Day 1)**.

---

## 1. Recommended Day-1 Topology: Hetzner Cloud + Cloudflare + R2

Keep compute and PostgreSQL 16 **co-located in the same Hetzner EU region** (`fsn1` Falkenstein or `nbg1` Nuremberg) to preserve `< 0.5 ms` RTT and `< 5 ms` inventory lock holds (ADR-002).

```mermaid
flowchart LR
    Users["Merchants & Packing Stations (*.omnihub.com)"] --> CF["Cloudflare (DNS + WAF + DDoS + Wildcard TLS)"]
    CF -->|"HTTPS 443 Only (CF IP Allowlist)"| FW["Hetzner Cloud Firewall"]
    FW --> Edge["Caddy / OmniHub.EdgeProxy (YARP BFF)"]

    subgraph VM["Hetzner Cloud VM (fsn1/nbg1 — CAX21 or CPX31, 4 vCPU / 8 GB RAM)"]
        Edge --> Web["Angular SPA Static Assets"]
        Edge --> Api["OmniHub.Api (.NET 11)"]
        Api --> PG[("PostgreSQL 16 (wal_level=logical, 127.0.0.1)")]
        Api --> Valkey[("Valkey 8 (127.0.0.1)")]
        Worker["OmniHub.ConnectorWorker"] --> Valkey
        Api -->|"OTLP + ApiKey"| Aspire["Aspire Dashboard (Tailscale Only)"]
    end

    PG -->|"Continuous WAL + Daily Base Backups (wal-g / pgBackRest)"| R2[("Cloudflare R2 (PITR Backups & tenants/{tenant_id}/ Labels)")]
    Admin["Operator Laptop"] -->|"Tailscale VPN (SSH + Aspire :18888)"| VM
```

### Component Breakdown & Estimated Cost
| Component | Choice | Est. Cost |
|---|---|---|
| **Compute + DB + Valkey** | 1× Hetzner Cloud `CAX21` (ARM64, 4 vCPU / 8 GB RAM) or `CPX31` (x86) in `fsn1`/`nbg1` | ~$8–$15 / mo |
| **DNS, Wildcard TLS (`*.omnihub.com`) & WAF** | Cloudflare Free tier (Full Strict SSL + Origin Certificate) | $0 / mo |
| **Off-Box PITR Backups & Object Storage** | Cloudflare R2 (10 GB free, zero egress) for `wal-g`/`pgBackRest` WAL archives & `tenants/{tenant_id}/labels/` | $0–$5 / mo |
| **Private Admin Access** | Tailscale (Personal/Free) for SSH + Aspire OpenTelemetry Dashboard | $0 / mo |
| **Deployment Tooling** | Docker Compose (or self-hosted **Coolify** for Git-push deploys) | $0 / mo |
| **Total Day-1 Cost** | | **~$10–$20 / mo** |

---

## 2. Why Co-Located PostgreSQL Matters (ADR-002)
- Each `InventoryLedger` transaction executes 3–4 sequential DB round-trips (`idempotency_keys` → `SELECT ... FOR UPDATE` → set-based CTE + `outbox_events` → `COMMIT`).
- Co-located / private-network Postgres (`0.2–0.5 ms` RTT) keeps lock holds under `2 ms` (**500+ concurrent reservations/sec** per hot SKU).
- Cross-cloud DB hosting (e.g., Hetzner ↔ AWS Frankfurt at `4–7 ms` RTT) inflates lock holds to `20–25 ms` and adds public-internet jitter.

---

## 3. Mandatory Security Hardening Checklist (15 Minutes on Provisioning)
1. **Hetzner Cloud Firewall:**
   - Allow inbound **TCP `443` ONLY from Cloudflare IP ranges** (plus `80` only if using HTTP-01 ACME).
   - **Block public SSH (`22`) completely**; access SSH exclusively over **Tailscale**.
2. **Internal-Only Bindings:**
   - Bind PostgreSQL (`5432`), Valkey (`6379`), `OmniHub.Api` (`5001`), and Aspire Dashboard (`18888` / `4317`) strictly to `127.0.0.1` or internal Docker networks.
   - Access Aspire Dashboard only via Tailscale with `BrowserToken` + OTLP `ApiKey` enabled (never `DOTNET_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS=true`).
3. **Production App Flags:**
   - Keep `ApiDocs:Enabled=false` in Production so `/openapi/v1.json` and `/scalar/v1` stay disabled.
   - Keep `AllowLocalEndpoints=false` on all production connectors so `OutboundUrlValidator` blocks plaintext HTTP, loopback, private RFC-1918, and cloud-metadata (`169.254.169.254`) SSRF targets.
4. **OS & Container Hygiene:**
   - Enable `unattended-upgrades` on Ubuntu/Debian.
   - Run .NET containers as non-root (`USER app`).
   - Store secrets outside Git (`.env` with `chmod 600` or Coolify/Docker secrets).

---

## 4. Backup & Disaster Recovery (PITR)
- Run PostgreSQL 16 with `wal_level=logical` (supports both PITR and future ADR-005 cell graduation) via `docker/postgres-pitr/Dockerfile` (`pgBackRest`).
- Configure **`pgBackRest`** in `.env.prod` (see `.env.prod.example`):
  - Continuous WAL archiving (`archive_command="pgbackrest --stanza=omnihub archive-push %p"`, `archive_timeout=300`) to an AES-256 encrypted Cloudflare R2 bucket.
  - Initialize stanza and take the first full base backup: `./scripts/ops/pg-backup.sh init`.
  - Install automated daily backups (`02:00 UTC`, full on Sundays, diff Mon–Sat) on the Hetzner VM:
    ```bash
    sudo cp deploy/systemd/omnihub-pg-backup.{service,timer} /etc/systemd/system/
    sudo systemctl daemon-reload
    sudo systemctl enable --now omnihub-pg-backup.timer
    ```
- **Automated PITR Restore Drill:**
  - Local end-to-end drill (ephemeral MinIO + migrations + pre-disaster `T1` time-travel restore + ADR-002 parity check):
    ```bash
    ./scripts/ops/pitr-restore-drill.sh --local
    ```
  - Monthly production R2 restore drill (restores latest encrypted R2 backup into a scratch container and verifies `SUM(on_hand_delta) == on_hand_qty`):
    ```bash
    ./scripts/ops/pitr-restore-drill.sh --from-env .env.prod
    ```

### Production Compose Deployment Commands
```bash
cp .env.prod.example .env.prod && chmod 600 .env.prod
# Populate strong secrets (openssl rand -hex 32) and place Cloudflare Origin Cert in .certs/cloudflare/{origin.crt,origin.key}
docker compose --env-file .env.prod -f docker-compose.prod.yml up -d --build
./scripts/ops/pg-backup.sh init
```

---

## 5. Growth & Scaling Path (Zero Schema Rewrites via ADR-005)
1. **Stage 1 (Day 1 — MVP):** Single Hetzner VM (`CAX21`/`CPX31`) + R2 backups (~$15/mo).
2. **Stage 2 (Growing SaaS):** Split PostgreSQL onto its own dedicated Hetzner VM connected over **Hetzner Private Network** (`< 0.5 ms` RTT) and add a read replica for reporting/reconciliation (~$35–$50/mo).
3. **Stage 3 (Enterprise "Whale" Graduation — ADR-005):** Provision a dedicated Hetzner box (or an AWS `eu-central-1` cell if required for enterprise compliance), backfill via PostgreSQL 15+ row-filtered logical replication (`WHERE tenant_id = 'X'`), flip `control_plane.tenants.cell_id`, and route transparently via `OmniHub.EdgeProxy`.
