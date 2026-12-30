# OmniHub — Architecture & Engineering Invariants

OmniHub is a greenfield multi-channel e-commerce OMS/PIM/WMS platform (BaseLinker-class) built on the **latest .NET (.NET 10/11+) + latest C# + PostgreSQL 16+**, grounded in *Designing Data-Intensive Applications (DDIA)*, *A Philosophy of Software Design (APOSD)*, and *Secure by Design* (with STRIDE threat modeling).

## Reference ADRs
Read the relevant ADR before making structural changes:
- @docs/adr/ADR-001-modular-monolith.md
- @docs/adr/ADR-002-inventory-ledger.md
- @docs/adr/ADR-003-canonical-gateways.md
- @docs/adr/ADR-004-derived-data-sync.md
- @docs/adr/ADR-005-cell-readiness.md
- @docs/adr/ADR-006-frontend-tenant-routing.md
- @docs/adr/ADR-007-ai-operability-readiness.md

## Tech Stack (Strict)
- **Runtime & Language:** Always target the **latest .NET framework/TFM** (currently .NET 10 LTS / .NET 11+ — check installed SDK) and **latest C#** (`<LangVersion>latest</LangVersion>`, `<Nullable>enable</Nullable>`, `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`), XML `.slnx`, and Central Package Management (`Directory.Packages.props`). Actively use modern C# and .NET BCL features (records, primary constructors, collection expressions, `field`-backed properties, pattern matching, `Guid.CreateVersion7()`, `TimeProvider`, `System.Threading.Lock`, `System.Text.Json` source generation, `TypedResults`, etc.) instead of legacy idioms.
- **Data Access:** `Npgsql` (hidden inside `OmniHub.Platform.Data` with `PrivateAssets="all"`) + `Dapper` / `Dapper.AOT` + SQL-first migrations (`DbUp` or `Grate`). No EF Core on `Inventory` or `Orders`; no Generic Repositories.
- **API, Frontend & Realtime:** ASP.NET Core Minimal APIs (`TypedResults`), SignalR, YARP BFF (`OmniHub.EdgeProxy`), Native AOT (`OmniHub.PrintDaemon`), and latest **Angular** SPA (standalone components, Signals, strict TypeScript) routed per tenant at `{slug}.omnihub.com` (ADR-006).
- **Messaging & Resilience:** Wolverine (MIT) or NATS JetStream, Valkey/Redis coalescing queues, `Microsoft.Extensions.Http.Resilience` (Polly v8), `System.Threading.RateLimiting`. Avoid MediatR and AutoMapper.
- **Testing:** Integration-first ("Testing Trophy") using `xUnit`, `NetArchTest` (`OmniHub.ArchTests`), `WebApplicationFactory<Program>`, `FakeTimeProvider`, `Testcontainers` (PostgreSQL/Valkey) for backend, and **Playwright** E2E/integration tests for the Angular frontend. Test through public `*.Contracts`, HTTP, or browser UI boundaries with a fresh `TenantId` per test; reserve unit tests for pure zero-I/O logic (never mock `ITenantDbRouter`, Dapper, or shallow `HttpClient` wrappers). Every new connector/vendor/external integration **must** include sanitized golden vendor fixtures, deterministic contract/failure-mode/multi-tenant isolation tests, `[Trait("Category", "LiveSandbox")]` canary tests (for nightly CI drift detection when a sandbox exists), and OpenTelemetry/deprecation-header observability.

## Non-Negotiable Module Rules (APOSD)
- Every bounded context has exactly **two projects**: `*.Contracts` (pure interfaces/records) and `*.Module` (all implementations `internal` except one public `*Module` registration class).
- Build **deep modules**—never create shallow pass-through Service/Manager/Repository layers.
- **Design as if from the beginning (APOSD Ch. 3 & 16):** Never bolt a fix or feature onto a broken abstraction with tactical conditionals; refactor the boundary so the resulting design looks as if it had been designed that way from day one.
- Modules may reference sibling `*.Contracts`, never sibling `*.Module` projects and never `OmniHub.Connectors.*`.
- Prefer application code + explicit transactions + set-based SQL CTEs over PL/pgSQL stored procedures (reserve PL/pgSQL only as an escape hatch for proven flash-sale lock bottlenecks).

## Security-First Invariants (*Secure by Design* & STRIDE)
Security is a first-class design requirement on **every** change—never a post-hoc checklist:
1. **Fail-Closed & Defense in Depth (Zero BOLA/IDOR):** Missing `TenantId`, unverified HMAC signatures, or missing tenant membership must deny immediately (`401`/`403`)—never fall back to a default tenant. Validate membership at `OmniHub.EdgeProxy` *and* scope every data-plane SQL query by `WHERE tenant_id = @TenantId`.
2. **Domain Primitives at Trust Boundaries:** Parse and validate untrusted inputs at the boundary into strict domain types (`TenantId`, validated `Slug`, 3-letter `Currency`, bounded quantities); never trust raw external IDs or paths.
3. **Parameterized SQL Only:** Never interpolate untrusted values into Dapper SQL strings or dynamic `ORDER BY` clauses (use strict allowlists for sort/enum tokens).
4. **Zero Secret / Token Leakage:** Never log, trace in OpenTelemetry, return in HTTP errors, or store in `outbox_events` / `RawDiagnosticPayload` any OAuth tokens, API keys, passwords, cookies, or webhook secrets. Browser auth must stay in `HttpOnly`, `Secure`, `SameSite=Lax` BFF cookies—never `localStorage`.
5. **Connector & Webhook Hardening (SSRF & DoS):** Verify every inbound webhook with `CryptographicOperations.FixedTimeEquals`, enforce outbound host allowlists (blocking loopback/private/cloud-metadata IPs in production) to prevent SSRF, and apply per-tenant rate limits.
6. **Sanitized Errors & Audit Trails:** Return safe, non-leaky error messages to callers (never stack traces or raw SQL/vendor internals) and keep immutable audit trails for security-relevant mutations.

## Cell-Readiness Rules (Zero-Cost Future Hardware Isolation)
1. **Every business table** (including child tables) must have a direct `tenant_id UUID NOT NULL` column.
2. **Entity IDs** must use `Guid.CreateVersion7()` (UUIDv7). Never use global `SERIAL`/`IDENTITY` for domain IDs; scope human-facing invoice/order numbers per tenant.
3. **No cross-tenant foreign keys or joins** (even for B2B catalog/order sharing).
4. **Never instantiate `NpgsqlConnection` or inject `NpgsqlDataSource` in modules**—always acquire connections/transactions through `ITenantDbRouter`.
5. **Namespace external edges by `tenant_id`:** S3 prefixes (`tenants/{tenant_id}/`), cache/coalesce keys, webhook URLs (`/webhooks/{channel}/{tenant_id}`), and print daemon handshakes.
6. **Keep `control_plane.*` separate from data-plane schemas** with zero cross-schema foreign keys.

## AI-Operability Readiness Rules (ADR-007 — Zero-Cost Future Agent & AIOps Safety)
1. **Ambient Dual-Identity Provenance (`IOperationContext`):** Persist `actor_type`, `actor_id`, `on_behalf_of_user_id`, `correlation_id`, and `causation_id`/`reason_ref` on append-only audit/ledger/outbox tables via DI—never thread actor parameters through commands, and cryptographically bind actor claims in `EdgeIdentitySigner`.
2. **Fail-Closed Risk Classification (`OperationRiskMetadata`):** Every `/api/*` endpoint must declare both `RequiredPermissionMetadata` and `OperationRiskMetadata` (`ReadOnly`, `ReversibleWrite`, `ExternalSideEffect`, or `FinancialOrSecurityImpact`, plus idempotency flag).
3. **Machine-Actionable Errors & State Affordances:** Include stable `OmniHubErrorCodes` + `retryable` + `correlationId` in `ProblemDetails`, and expose deterministic `AllowedActions` (`OperationalAffordance`) on operational state DTOs.
4. **Explicit Taint Classification & Centralized Sanitization:** Annotate untrusted buyer/vendor free-text fields on canonical contracts with `[UntrustedExternalText]` and sanitize all diagnostic text/exports through `DiagnosticSanitizer`.

## Mandatory Default Design Skills
All non-trivial code, API, schema, and integration changes **must** apply these three skills by default (read their `SKILL.md` before designing or refactoring):
- @.agents/skills/software-design/SKILL.md (`/software-design`) — Apply *A Philosophy of Software Design* ("Design It Twice", deep modules, "design as if from the beginning", and complexity/red-flag audits).
- @.agents/skills/data-intensive-design/SKILL.md (`/data-intensive-design`) — Apply *Designing Data-Intensive Applications* (ACID transactions, lock hierarchy, schema evolution, outbox/CDC, and partial-failure handling).
- @.agents/skills/security-by-design/SKILL.md (`/security-by-design`) — Apply *Secure by Design*, STRIDE threat modeling, and OWASP API/ASVS checks.

### Scaffolding Skills (On Demand)
- `/new-module {Name}` — Scaffold a bounded-context module pair (`*.Contracts` + `*.Module`).
- `/new-connector {Vendor} {marketplace|courier|both}` — Scaffold an isolated connector with split Polly v8 pipelines.

## Definition of Done
Before finishing any feature or non-trivial code change:
1. Run `dotnet build` and `dotnet test` (including `OmniHub.ArchTests`, plus Angular build & Playwright E2E when frontend/BFF code changed).
2. Send the uncommitted changes to a read-only `research` subagent for an adversarial code review applying all three design skills (`/software-design`, `/data-intensive-design`, `/security-by-design`), and fix any Critical/High findings.
3. Always commit the verified changes to git with a clear conventional commit message once the build, tests, and subagent review are green.
