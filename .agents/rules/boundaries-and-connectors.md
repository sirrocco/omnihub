---
trigger: glob
globs: "src/Connectors/**/*.cs, src/Modules/**/*.cs, src/Host/**/*.cs, tests/OmniHub.ArchTests/**/*.cs"
description: "Enforce APOSD information hiding, canonical connector failure contracts (ADR-003), host composition-root discipline (ADR-001), and NetArchTest boundaries."
---

# Connector, Host & Module Boundary Rules (ADR-001 & ADR-003)

1. **Zero Vendor Leakage & Zero Vendor Switches:**
   - External marketplace or carrier DTOs, status strings, webhook header names, topic names, and error codes must stay `internal` inside `OmniHub.Connectors.{Vendor}` and map immediately to canonical types in `OmniHub.Connectors.Sdk`.
   - Never write `switch` / `if` branches on vendor names (`"shopify"`, `"vendure"`, etc.) in `src/Host/` or `src/Modules/`.
   - Connectors must never reference `OmniHub.Platform.Data`, `Npgsql`, `Dapper`, or any `*.Module` project.

2. **Thin Composition Root (`src/Host/OmniHub.Api`) & DB-Free Worker (`src/Host/OmniHub.ConnectorWorker`):**
   - `OmniHub.Api` is strictly a composition root and HTTP/SignalR host: never add `.sql` migrations, `Dapper`, `Npgsql`, `OmniHub.Connectors.*` references, or fire-and-forget `Task.Run` background jobs to `OmniHub.Api`.
   - New data-plane tables and stores belong in a proper two-project module under `src/Modules/{Name}/` (`*.Contracts` + `*.Module`).
   - All external marketplace/carrier HTTP I/O, webhook verification, and outbox/sync job workers belong in `OmniHub.ConnectorWorker`, which must stay free of `OmniHub.Platform.Data` and `*.Module` references.

3. **Explicit Partial-Failure Contracts (DDIA Ch. 8):**
   - Never model external side-effect calls (like shipping label creation) as booleans or generic exceptions.
   - Return explicit discriminated outcomes distinguishing `Created`, `RejectedPermanent`, `RetryableFailure`, and `UncertainTimeout` (which triggers reconciliation by `idempotencyKey` before ever re-creating a billable label).
   - Wrap all outbound `IListingPublisher` and `ICarrierGateway` calls in `ExecutionModePolicy` so Shadow Mode is enforced uniformly.

4. **Dual-Path Marketplace Ingestion & Cross-Cutting Parity:**
   - Every `IOrderProvider` must support both webhook normalization and cursor-based reconciliation polling using `(tenant_id, channel_id, channel_account_id, external_order_id)` as the idempotency key.
   - When introducing a multi-tenant scoping key (e.g. `channel_account_id`) or connector contract (`IChannelAccountConfigResolver`), apply it uniformly across all sibling modules and connectors rather than leaving older connectors single-tenant.

5. **Public Visibility Discipline:**
   - Inside any `*.Module` project, only the static `*Module` DI/endpoint registration class may be `public`. Keep handlers, SQL queries, and internal models `internal`.

6. **Mandatory Verification, Drift Detection & Observability for Every External Integration:**
   - No new connector, marketplace, courier, or external provider (e.g., e-Factura/invoicing) is complete without:
     1. **Sanitized Golden Vendor Fixtures** + deterministic contract/failure-mode/multi-tenant tests in `tests/OmniHub.Connectors.{Vendor}.Tests/`.
     2. **Live Sandbox Canary Tests** tagged `[Trait("Category", "LiveSandbox")]` (when the vendor offers a sandbox/dev environment) so nightly CI detects upstream breaking changes.
     3. **Observability & Deprecation Signals:** Pin explicit vendor API versions where supported, emit structured OpenTelemetry metrics/logs for permanent vs. retryable vs. timeout outcomes and vendor deprecation headers (`Deprecation`, `Sunset`, vendor-specific deprecation headers), and never log credentials or PII.
