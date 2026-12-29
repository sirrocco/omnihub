---
trigger: glob
globs: "tests/**/*.cs, tests/e2e/**/*.ts, src/Web/**/*.spec.ts"
description: "Enforce OmniHub's integration-first Testing Trophy strategy for backend (Testcontainers PostgreSQL, tenant-per-test isolation, FakeTimeProvider) and frontend (Playwright E2E/integration-first)."
---

# Testing Strategy & Invariants (Testing Trophy)

Prefer **integration and E2E tests** against real infrastructure over mock-heavy unit tests—for both backend (.NET) and frontend (Angular). Never mock `ITenantDbRouter`, Dapper, internal `*.Module` classes, or shallow Angular `HttpClient` wrappers just to chase unit-test coverage.

## Backend (.NET)

1. **Test Layers:**
   - **`OmniHub.ArchTests`:** `NetArchTest` boundary checks and static SQL table-ownership checks.
   - **`OmniHub.{Module}.IntegrationTests` (Primary):** Real PostgreSQL via `Testcontainers.PostgreSql` (shared per collection via xUnit `ICollectionFixture`, migrated once with DbUp). Exercise modules strictly through public `*.Contracts` interfaces or Minimal API endpoints (`WebApplicationFactory<Program>`).
   - **`OmniHub.Connectors.{Vendor}.Tests` (Required for EVERY new connector/vendor/external integration):**
     - **PR-time Contract & Failure-Mode Tests (deterministic, zero live network):** Use stub `HttpMessageHandler` / `WireMock.Net` paired with **recorded, sanitized golden vendor fixtures** (`Fixtures/*.json` / `*.xml`, covering regional/regulatory quirks such as diacritics, B2B/fiscal fields, COD, refunds, and vendor error bodies) to verify source-gen mapping, Polly v8 split pipelines (`Read` vs. zero-retry `SideEffect` → `UncertainTimeout`), per-tenant rate limiting, multi-tenant credential/secret isolation, `OutboundUrlValidator` SSRF blocking, Shadow Mode interception, and webhook/poller parity.
     - **Nightly Live Sandbox Canary Tests (`[Trait("Category", "LiveSandbox")]`):** Every external vendor with a sandbox/dev account (e.g., Shopify Dev Store, eMAG Sandbox, FAN Courier test account, invoicing providers) must include a canary test class gated by `[Trait("Category", "LiveSandbox")]` (skipped cleanly when sandbox credentials are absent locally, executed nightly in CI) covering auth/token refresh, read/poll, and safe create+cancel round-trips to catch upstream API drift before merchants do.
   - **`OmniHub.E2E.Tests`:** High-value cross-module golden paths via `WebApplicationFactory<Program>` + real `Testcontainers` (PostgreSQL + Valkey/Redis), stubbing only external third-party HTTP edges.
   - **Unit Tests (Narrow):** Use only for pure, branch-heavy logic with zero I/O (e.g., bundle math, HMAC verification, rule evaluation).

2. **Fast, Parallel Isolation:**
   - Mint a fresh `TenantId` (`Guid.CreateVersion7()`) per test so integration tests run safely in parallel against one shared PostgreSQL container without truncating tables between tests. (Reset/scope explicitly only for global queries like outbox polling.)

3. **Required High-Signal Coverage:**
   - **Concurrency & Deadlocks:** Parallel multi-task reservations on hot SKUs and opposite-order multi-SKU locks proving zero overselling and zero deadlocks.
   - **Idempotency:** Duplicate `idempotency_key` replays, repeated `ReleaseAsync()`, and duplicate scanner commits.
   - **Tenant Isolation:** Assert Tenant A cannot read or mutate Tenant B's data.
   - **Deterministic Time:** Inject `TimeProvider` and use `FakeTimeProvider` for FEFO expiry, idempotency TTLs, and debounce windows—never `Task.Delay` or flaky wall-clock assertions.

## Frontend (Angular + Playwright)

1. **Playwright E2E & Integration Tests (Primary — `tests/e2e/`):**
   - Run Playwright against the real Angular app + `OmniHub.EdgeProxy` / `OmniHub.Api` + `Testcontainers` PostgreSQL (stubbing only external marketplace/courier HTTP boundaries).
   - **Tenant-per-test isolation:** Provision a fresh tenant (`TenantId` + unique `{slug}`) per test via a test-only setup fixture so Playwright workers execute in parallel without shared-state collisions.
   - **Resilient selectors & assertions:** Prefer accessible, user-facing locators (`getByRole`, `getByLabel`, `getByText`; `data-testid` only as a last resort) and web-first auto-retrying assertions—never arbitrary `waitForTimeout` sleeps.
   - **Required UI Coverage:**
     - Subdomain tenant routing (`{slug}.omnihub.com`) & `HttpOnly` BFF cookie auth, including cross-tenant access denial.
     - Order inbox → detail read-your-writes mutations and live SignalR updates.
     - Barcode-first Packing Station workflow, including `LabelCreationOutcome.UncertainTimeout` rendering as a locked *"Reconciling with carrier…"* state that blocks duplicate label clicks.
2. **Angular Unit Tests (Narrow):**
   - Reserve for pure, branch-heavy frontend logic with zero DOM/HTTP plumbing (e.g., Signal state reducers, barcode parsers, form validators).
