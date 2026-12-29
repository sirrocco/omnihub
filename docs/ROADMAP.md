# OmniHub — Staged Delivery Roadmap (PoC → Merchant MVP → Scale)

> **Looking for live TODO / DONE tracking?** See [PRODUCTION-CHECKLIST.md](./PRODUCTION-CHECKLIST.md) for the milestone-gated Go-Live checklist.

This roadmap breaks OmniHub into incremental stages with hard test gates so each phase builds directly on the previous contracts with **zero throwaway rewrites**.

- **Track A (Phases 0–3):** Architectural PoC proving all 6 ADRs end-to-end with sandbox connectors and a thin Angular operator UI.
- **Track B (Phases 4–5):** Merchant-usable BaseLinker-class MVP (multi-channel listing sync, bulk fulfillment, custom statuses + lightweight automations, invoicing/returns, and first real connectors).
- **Track C (Phases 6–7):** High-scale derived projections, durable workflows, local print hardware, and enterprise cell isolation.

---

## Track A — Architectural PoC (Proves ADRs 001–006)

### Phase 0: Solution Skeleton, Local Infra & Boundary Guardrails
- **ADRs:** ADR-001, ADR-005
- **Deliverables:**
  - `Directory.Build.props` (latest installed .NET TFM, `<LangVersion>latest</LangVersion>`, `<Nullable>enable</Nullable>`, `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`), `Directory.Packages.props`, and `OmniHub.slnx`.
  - Platform libraries: `OmniHub.Platform.Abstractions` (`TenantId`, `ITenantContext`, `ITenantStorageRouter`), `OmniHub.Platform.Data` (`ITenantDbRouter`, `StaticSingleCellResolver`, `Npgsql` with `PrivateAssets="all"`), and `OmniHub.Platform.Messaging` (stub registration).
  - Skeleton module pairs (`*.Contracts` + `*.Module` with strict `internal` visibility): `ControlPlane`, `Inventory`, `Orders`.
  - Hosts: `src/Host/OmniHub.Api` (Minimal API composition root) and `src/Host/OmniHub.EdgeProxy` (YARP BFF skeleton).
  - Local infra: `docker-compose.yml` (or .NET Aspire AppHost) starting PostgreSQL 16+ and Valkey/Redis in one command.
  - `tests/OmniHub.ArchTests`: all NetArchTest module/connector boundary rules + static SQL table-ownership check.
- **Exit Gate:** `dotnet build` succeeds with zero warnings; `dotnet test tests/OmniHub.ArchTests` is green.

### Phase 1: Core Transactional Spine (`ControlPlane`, `Catalog`, `Inventory`, `Orders`)
- **ADRs:** ADR-001, ADR-002, ADR-005, ADR-006
- **Deliverables:**
  - **`ControlPlane` + `OmniHub.EdgeProxy`:** Tenant registry (`TenantId`, `slug`, `cell_id = "shared-1"`), reserved system slugs, local user/RBAC (`Admin`, `Packer`), and BFF `HttpOnly` subdomain-scoped cookie auth validating `Host` slug against user membership.
  - **`Catalog` (minimal):** SKUs, 1-level bundles/kits, and **`ChannelListings`** mapping (1 internal SKU ↔ N external channel offer IDs with price/pack multiplier).
  - **`Inventory` (full ADR-002):** `IInventoryLedger` (`Receive`, `Reserve`, `Release`, `CommitPick`, `Adjust`), 4-step global lock hierarchy, FIFO/FEFO cost layers, `idempotency_keys`, append-only `inventory_ledger` + immutability trigger, and transactional `outbox_events`.
  - **`Orders` (core lifecycle):** Order intake (never drop an order—route unmapped SKUs or zero-stock lines into explicit `Unmapped` / `Backordered` exception states), bundle expansion, atomic stock reservation, pick commit, and cancellation/release.
- **Exit Gate:** `Testcontainers` PostgreSQL integration tests pass for hot-SKU concurrency, opposite-order multi-SKU deadlock safety, idempotent replays, ledger-vs-balance zero-drift reconciliation, and cross-tenant isolation.

### Phase 2: Connector Runtime, Coalesced Sync & Sandbox Loop
- **ADRs:** ADR-003, ADR-004
- **Deliverables:**
  - `OmniHub.Connectors.Sdk` (`IOrderProvider`, `IListingPublisher`, `ICarrierGateway`, `LabelCreationOutcome`) and `OmniHub.ConnectorWorker` host.
  - Outbox relay + per-`(tenant_id, channel_id)` fair-scheduled Valkey/Redis coalescing queues (2–5s debounce for stock and price pushes).
  - **Sandbox Marketplace connector:** Webhook + cursor-based reconciliation poller (shared mapper & idempotency key), coalesced stock/price push, and **outbound tracking-number + "Shipped" status push-back**.
  - **Sandbox Courier connector:** Split Polly v8 pipelines (`Read` vs. `SideEffect` with zero auto-retries), PDF/ZPL stub label generation, and fault-injection toggle for `UncertainTimeout` → `ReconcileLabelAsync`.
- **Exit Gate:** Connector fault-injection tests (`400`, `429 + Retry-After`, socket timeout → zero duplicate POSTs), dual-path webhook/poller parity tests, and end-to-end async stock-coalescing & tracking push-back tests are green.

### Phase 3: Thin Angular Operator UI & Playwright Golden Path
- **ADRs:** ADR-004, ADR-006
- **Deliverables:**
  - Latest Angular SPA (`src/Web/omnihub-web`, standalone components, Signals, strict TypeScript) served behind `OmniHub.EdgeProxy` at `{slug}.localhost` + central `app.localhost` login/workspace picker.
  - SignalR hub routed per tenant through `EdgeProxy`.
  - **UX Direction:** Combine BaseLinker-style operational density (keyboard/barcode-first packing, bulk order tables) with clean commerce admin UX patterns inspired by **Vendure Admin UI** (variant matrices, channel-extension facets, and clear order fulfillment/audit timelines).
  - **4 core operational screens:**
    1. **Inventory & Warehouses:** Receive stock, view `on_hand` / `reserved` / `available` balances, inspect append-only ledger trail.
    2. **Catalog & Listing Map:** Manage SKUs, bundles, and SKU ↔ external listing mappings.
    3. **Orders Inbox & Detail:** Filter orders (including `Unmapped` / `Backordered` queue), inspect reservations, shipments, and status timeline (primary PostgreSQL read-your-writes on detail).
    4. **Barcode-First Packing Station:** Scan/enter SKU → commit pick → generate shipping label, rendering `UncertainTimeout` as a locked *"Reconciling with carrier…"* state updated live via SignalR.
- **Exit Gate:** Playwright E2E suite (`tests/e2e/`) passes in parallel with fresh tenant-per-test fixtures covering the full golden path (*receive → ingest → map/reserve → pack → label + timeout reconcile → tracking pushed*) and cross-tenant subdomain denial.

---

## Track B — Merchant-Usable BaseLinker MVP

### Phase 4: Merchant Productivity, Automations, Returns & Invoicing
- **ADRs:** ADR-002, ADR-004, ADR-005
- **Deliverables:**
  - **Bulk Fulfillment:** Multi-select bulk order actions (batch pick-list generation, bulk courier label creation, bulk status updates).
  - **Custom Order Statuses & Lightweight `IF/THEN` Automations:** Per-tenant status pipelines + deterministic event-driven rules (e.g., *Order Paid → Reserve & move to "To Pick"*; *Label Created → Push tracking & move to "Shipped"*), implementing ADR-004's `hop_count` (max 5) and `automation_execution_log` so Temporal can replace the execution engine later without schema or domain rewrites.
  - **Returns / RMA:** Restock returned goods via `RETURN` ledger movement type with condition tracking (sellable vs. damaged).
  - **Invoicing / Documents (minimal):** Per-tenant sequential invoice numbering (ADR-005 counter table), VAT calculation, PDF generation, and outbound accounting webhook hook.
  - **Observability:** OpenTelemetry traces and metrics covering DB transaction/lock duration, outbox lag, queue depth, and connector error rates.
- **Exit Gate:** Integration & Playwright E2E coverage for bulk fulfillment, automation hop-cap cycle protection, returns restocking, and gap-free per-tenant invoice numbering under concurrency.

### Phase 5: First Real Production Connectors & Live Webstore Demo
- **ADRs:** ADR-003, ADR-004
- **Deliverables:**
  - **1 Self-Hosted Real Webstore Connector (`OmniHub.Connectors.Vendure`):** Optional `docker-compose --profile demo` **Vendure** storefront + connector built via `/new-connector Vendure marketplace` (GraphQL cursor polling + webhook ingestion, coalesced stock/price push, and tracking-number push-back). Enables a realistic, zero-approval live checkout-to-fulfillment demo locally and acts as a real connector for Vendure merchants.
  - **1 External Marketplace Connector** (e.g., Shopify or Allegro/eMAG) built via `/new-connector` with OAuth/API-key tenant onboarding, real anonymized JSON fixtures, webhook HMAC verification, cursor polling, stock/price sync, and tracking push-back.
  - **1 Real Courier Connector** (e.g., InPost or DPD/Shippo) with real label creation and timeout reconciliation.
  - **Integrations UI:** Self-serve channel connection wizard, sync lag indicators, and failed-job / DLQ inspection + safe retry controls.
- **Exit Gate:** Live end-to-end order-to-label-to-tracking loop verified against the local Docker Vendure storefront and external sandbox/staging accounts; contract tests and `OmniHub.ArchTests` green.

---

## Track C — Scale & Enterprise Expansion (Post-MVP)

### Phase 6: Derived Search, Analytics & Durable Workflows
- **ADRs:** ADR-004
- **Deliverables:**
  - **Meilisearch / OpenSearch** derived projection for sub-50ms full-text order/SKU search fed via outbox/CDC.
  - **ClickHouse** derived projection for margin, channel profitability, and picker/packer KPI dashboards.
  - Upgrade automation engine to **Temporal .NET SDK** preserving existing rule definitions and `automation_execution_log` UX.

### Phase 7: Warehouse Hardware & Dedicated-Cell Graduation
- **ADRs:** ADR-005, ADR-006
- **Deliverables:**
  - **Native AOT `OmniHub.PrintDaemon`** for silent local ZPL/PDF thermal printing paired via tenant-scoped workstation handshake.
  - Mobile-friendly WMS picking/receiving companion view.
  - Enterprise **SAML/OIDC SSO** per tenant subdomain.
  - Verified **Dedicated-Cell Graduation Runbook** (PostgreSQL 15+ row-filtered logical replication `WHERE tenant_id = 'X'` + S3 prefix sync + ~60s YARP cell cutover) tested end-to-end in staging.
