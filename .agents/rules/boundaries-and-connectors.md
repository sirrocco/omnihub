---
trigger: glob
globs: "src/Connectors/**/*.cs, src/Modules/**/*.cs, tests/OmniHub.ArchTests/**/*.cs"
description: "Enforce APOSD information hiding, canonical connector failure contracts (ADR-003), and NetArchTest boundaries."
---

# Connector & Module Boundary Rules (ADR-001 & ADR-003)

1. **Zero Vendor Leakage:**
   - External marketplace or carrier DTOs, status strings, and error codes must stay `internal` inside `OmniHub.Connectors.{Vendor}` and map immediately to canonical types in `OmniHub.Connectors.Sdk`.
   - Connectors must never reference `OmniHub.Platform.Data`, `Npgsql`, `Dapper`, or any `*.Module` project.

2. **Explicit Partial-Failure Contracts (DDIA Ch. 8):**
   - Never model external side-effect calls (like shipping label creation) as booleans or generic exceptions.
   - Return explicit discriminated outcomes distinguishing `Created`, `RejectedPermanent`, `RetryableFailure`, and `UncertainTimeout` (which triggers reconciliation by `idempotencyKey` before ever re-creating a billable label).

3. **Dual-Path Marketplace Ingestion:**
   - Every `IOrderProvider` must support both webhook normalization and cursor-based reconciliation polling using `(tenant_id, channel_id, external_order_id)` as the idempotency key.

4. **Public Visibility Discipline:**
   - Inside any `*.Module` project, only the static `*Module` DI/endpoint registration class may be `public`. Keep handlers, SQL queries, and internal models `internal`.
