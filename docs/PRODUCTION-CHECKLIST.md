# OmniHub — Production Readiness Checklist (TODO / DONE)

This is the **single living execution checklist** for taking OmniHub from working PoC to a production multi-tenant SaaS for Romanian & EU merchants.

- **Architecture & Phase Vision:** [ROADMAP.md](./ROADMAP.md)
- **Pilot Rollout Playbook:** [PILOT-SHADOW-ROLLOUT.md](./PILOT-SHADOW-ROLLOUT.md)
- **Hosting & Security Baseline:** [HOSTING-AND-DEPLOYMENT.md](./HOSTING-AND-DEPLOYMENT.md)

**How to use this file:** Work strictly top-to-bottom by **Gate**. Don't pull Gate 3 or Gate 4 items ahead of an unchecked blocker in Gate 1 or Gate 2. When a PR completes an item, flip `- [ ]` → `- [x]` in the same commit.

---

## Foundation Already Built (Baseline Snapshot)

- [x] **Modular Monolith & Guardrails (ADR-001, ADR-005):** 8 bounded-context module pairs (`ControlPlane`, `Catalog`, `Inventory`, `Orders`, `Shipping`, `Integrations`, `Automation`, `Invoicing`) with strict `*.Contracts`/`*.Module` boundaries enforced by `OmniHub.ArchTests` (11 arch tests).
- [x] **Inventory Ledger & Outbox (ADR-002):** Append-only `inventory_ledger`, 4-step lock hierarchy, FIFO/FEFO cost layers, idempotency keys, transactional `outbox_events`, returns restock/quarantine, and Testcontainers Postgres integration tests (21 tests).
- [x] **Canonical Connector Runtime (ADR-003, ADR-004):** `OmniHub.Connectors.Sdk`, `OmniHub.ConnectorWorker` (isolated `/webhooks/{channel}/{tenantId}/{accountId}`, `StockSyncCoalescer`, `SyncJobWorker`, `OutboxStockSyncWorker`, `ShipmentDispatchWorker`), `OutboundUrlValidator` (SSRF protection), and `TenantExecutionMode.Shadow`/`Live` kill switch.
- [x] **Initial Connectors:** `Sandbox`, `Vendure`, `Shopify` (OAuth/REST + webhooks + listing/order sync), and `FanCourier` (COD, FANbox, `UncertainTimeout` reconciliation, PDF/ZPL) with 24 stubbed connector tests.
- [x] **EdgeProxy BFF & Api Security Skeleton (ADR-006):** Subdomain-scoped `HttpOnly` signed cookies, HMAC-signed `X-Tenant-Id` forwarding, fail-closed API middleware, `PostgresXmlRepository` for persisted DataProtection keys, and OpenTelemetry OTLP export.
- [x] **Operator Angular SPA:** 6 core views (`Orders`, `Packing Station`, `Inventory`, `Catalog`, `Automations`, `Integrations`) + 5 mocked Playwright UI tests.

---

## Gate 0 — Safety Net First (Automation, Tests & Observability)
> **Why first:** With 8 modules, 3 hosts, an Angular SPA, and external connectors, you can't manually re-verify everything after each change. Build this lightweight force-multiplier first so every Gate 1–3 feature ships safely with near-zero regression risk.
> **Exit Criteria:** Every PR automatically proves build + arch + DB + HTTP/BFF + UI; live/prod behavior is visible in one dashboard with automated alerts.

- [x] **CI Pipeline (`.github/workflows`):** Automatically run `dotnet build` (`TreatWarningsAsErrors`), `dotnet test` (ArchTests + Testcontainers Integration + HTTP E2E + Connector tests), Angular build, and Playwright tests on every PR (`.github/workflows/ci.yml`).
- [x] **HTTP / BFF Integration Tests (`WebApplicationFactory`):** `tests/OmniHub.E2E.Tests` covers `EdgeProxy` → `Api` → `ConnectorWorker`: subdomain spoofing denial (`403`), missing/expired cookie (`401`), worker/admin key enforcement, and inbound Shopify webhook HMAC verification.
- [x] **Full-Stack Playwright Smoke E2E:** Added `tests/e2e/tests/full-stack-smoke.spec.ts` + `playwright.fullstack.config.ts` (`npm --prefix tests/e2e run test:fullstack`) against a real `EdgeProxy` + `Api` + Postgres stack (zero `page.route` mocks).
- [x] **Recorded Golden Vendor Fixtures + Nightly Live Sandbox Canaries:** Added sanitized Romanian golden fixtures + `[Trait("Category", "LiveSandbox")]` canaries for Shopify & FAN Courier, plus nightly `.github/workflows/live-sandbox-canaries.yml`.
- [x] **Observability Baseline across all 3 Hosts:** Standardized OTLP traces/metrics/logs across `EdgeProxy`, `Api`, and `ConnectorWorker`, plus `ConnectorTelemetry` (`omnihub.connector.outcomes` & `omnihub.connector.deprecation_warnings`) in `OmniHub.Connectors.Sdk`. *(Wire Slack/Telegram/email alert rules once deployed in Gate 1.)*

---

## Gate 1 — First Pilot Merchant in Shadow Mode (Zero-Risk Real Data)
> **Exit Criteria:** 1 real merchant (e.g., Shopify + FAN Courier) is connected in `Shadow` mode on production infrastructure, ingesting real orders and tracking ledger parity with zero security holes.

### Must-Have Blockers
- [x] **Real User Auth & Tenant Membership (CRITICAL):** Replaced dev-only email lookup with global `control_plane.users` + `tenant_memberships` + server-backed `sessions` (SHA-256 token hashes, partial hot index, throttled `last_seen_at`) + `security_audit_log`, PBKDF2-SHA512 with timing-safe dummy verify & 5-attempt lockout, full-claim HMAC between `EdgeProxy` and `Api`, permission-based RBAC (`Admin`/`Operator`/`Packer` + `extra_permissions`), Platform Admin flag, server-enforced `must_change_password`, and Angular `/login`, `/change-password`, and `/team` views.
- [ ] **Production Packaging & Deployment:** Add non-root `Dockerfile`s + `docker-compose.prod.yml` for `OmniHub.EdgeProxy`, `OmniHub.Api`, `OmniHub.ConnectorWorker`, and `omnihub-web`, deployed to Hetzner + Cloudflare + Tailscale per [HOSTING-AND-DEPLOYMENT.md](./HOSTING-AND-DEPLOYMENT.md). *(Non-root Dockerfiles, Caddy ingress, `--migrate-only`, `docker-compose.prod.yml`, and local stack smoke verified; pending live Hetzner + Cloudflare + Tailscale cutover.)*
- [ ] **Production Backup & PITR Verification:** Enable PostgreSQL `wal_level=logical` + `wal-g`/`pgBackRest` continuous archiving to Cloudflare R2 and execute one verified restore drill checking `SUM(on_hand_delta) == on_hand_qty`. *(`docker/postgres-pitr`, `pg-backup.sh`, systemd timers, and automated local PITR time-travel + ADR-002 parity drill verified; pending live R2 bucket drill via `--from-env .env.prod`.)*

---

## Gate 2 — First Live RO Merchant Cutover (Revenue-Ready MVP)
> **Exit Criteria:** Merchant #1 flips from `Shadow` → `Live` and fulfills real daily orders end-to-end (order intake → stock sync → pick/pack → FAN Courier label → RO fiscal invoice → tracking push-back) with zero manual DB intervention.

### Must-Have Blockers
- [ ] **RO Fiscal & Regulatory Fields on Canonical Contracts:** Add optional, backwards-compatible billing/fiscal fields to `CanonicalOrderEvent` / `CanonicalOrderLine` (`BillingAddress`, buyer `TaxId`/CUI, `CompanyRegistrationNumber`/J-number, `IsB2B`, per-line `TaxRate`/`TaxAmount`) + a namespaced `Extensions` dictionary (per ADR-003, persisted in `JSONB`) for market-specific regulations (`ro.etransport.uit`, `ro.sgr.*`).
- [ ] **Romanian Invoicing & RO e-Factura Path:** Either integrate a Romanian invoicing provider (Oblio / SmartBill / FGO) via a clean connector contract OR add compliant PDF generation + ANAF e-Factura UBL 2.1 XML export from `OmniHub.Invoicing`.
- [ ] **Label & Document Object Storage (R2/S3):** Implement `ITenantStorageRouter` backed by Cloudflare R2/S3 (`tenants/{tenant_id}/labels/`, `tenants/{tenant_id}/invoices/`) so shipping labels and invoices are persisted durably outside Postgres/memory.
- [ ] **Failed-Job / DLQ Inspection & Safe Retry UI:** Surface failed sync jobs, `UncertainTimeout` shipments, and dead-lettered webhook/stock events in the Angular UI with operator-safe error messages and one-click idempotent retry.
- [ ] **Real SignalR Live Updates in Packing Station:** Verify `UncertainTimeout` reconciliation and new order arrival update the browser live through `EdgeProxy` without manual page refresh.

---

## Gate 3 — Multi-Tenant GA (Merchants #2–#50)
> **Exit Criteria:** New merchants can be onboarded smoothly without developer hand-holding, and the core Romanian marketplace/courier matrix is covered.

### High-Priority Growth & Hardening
- [ ] **eMAG Marketplace Connector:** Built via `/new-connector` covering dual-path order ingestion, Romanian B2B/fiscal fields, eMAG AWB (`ICarrierGateway` with `ChannelAlreadyNotified: true`), stock/price push, golden fixtures, and nightly sandbox canary.
- [ ] **Second RO Courier Connector:** Sameday (easybox) or DPD Romania built via `/new-connector` with split Polly v8 pipelines and `UncertainTimeout` reconciliation.
- [ ] **Connector Deprecation & Drift Telemetry:** Parse and emit structured metrics/alerts for vendor deprecation headers (`Deprecation`, `Sunset`, `X-Shopify-API-Deprecated-Reason`) and pin explicit vendor API versions.
- [ ] **Self-Serve Tenant Onboarding & Workspace Switcher:** `app.omnihub.com` login/workspace picker, invite team members (`Admin` / `Packer`), and automated webhook registration on channel connect.
- [ ] **Rate-Limit & Abuse Protection at EdgeProxy:** Per-IP / per-tenant rate limiting on `/bff/login` and `/webhooks/*`, plus audit log viewer in UI for security-sensitive mutations.
- [ ] **Order Detail & Returns UI Polish:** Full RMA/returns workflow in UI (sellable restock vs. damaged quarantine) and bulk packing/printing ergonomics validated with real warehouse packers.

---

## Gate 4 — Scale & Enterprise (Nice-to-Have / Post-MVP)
> **Exit Criteria:** Only pull items here when customer demand or measured bottlenecks justify the operational complexity.

- [ ] **Native AOT `OmniHub.PrintDaemon`:** Silent local thermal ZPL/PDF printing via tenant-scoped workstation handshake (eliminates browser print dialog).
- [ ] **Meilisearch / OpenSearch Derived Projection (ADR-004):** Sub-50ms full-text search across hundreds of thousands of orders/SKUs fed via outbox/CDC.
- [ ] **ClickHouse Analytics Projection:** Margin, channel profitability, and picker/packer KPI dashboards.
- [ ] **Temporal .NET SDK Workflow Upgrade:** Replace lightweight `IF/THEN` automation runner while preserving existing rule definitions and `automation_execution_log`.
- [ ] **Enterprise SSO (SAML / OIDC)** per tenant subdomain.
- [ ] **Dedicated-Cell Graduation Runbook (ADR-005):** Staging-tested PostgreSQL logical replication (`WHERE tenant_id = 'X'`) + R2 prefix sync + ~60s YARP cell cutover.
- [ ] **Additional EU Channels:** Allegro, Amazon SP-API, WooCommerce, PrestaShop, InPost, DHL.
