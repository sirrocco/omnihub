# OmniHub — Architecture & Engineering Invariants

OmniHub is a greenfield multi-channel e-commerce OMS/PIM/WMS platform (BaseLinker-class) built on the **latest .NET (.NET 10/11+) + latest C# + PostgreSQL 16+**, grounded in *Designing Data-Intensive Applications (DDIA)* and *A Philosophy of Software Design (APOSD)*.

## Reference ADRs
Read the relevant ADR before making structural changes:
- @docs/adr/ADR-001-modular-monolith.md
- @docs/adr/ADR-002-inventory-ledger.md
- @docs/adr/ADR-003-canonical-gateways.md
- @docs/adr/ADR-004-derived-data-sync.md
- @docs/adr/ADR-005-cell-readiness.md
- @docs/adr/ADR-006-frontend-tenant-routing.md

## Tech Stack (Strict)
- **Runtime & Language:** Always target the **latest .NET framework/TFM** (currently .NET 10 LTS / .NET 11+ — check installed SDK) and **latest C#** (`<LangVersion>latest</LangVersion>`, `<Nullable>enable</Nullable>`, `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`), XML `.slnx`, and Central Package Management (`Directory.Packages.props`). Actively use modern C# and .NET BCL features (records, primary constructors, collection expressions, `field`-backed properties, pattern matching, `Guid.CreateVersion7()`, `TimeProvider`, `System.Threading.Lock`, `System.Text.Json` source generation, `TypedResults`, etc.) instead of legacy idioms.
- **Data Access:** `Npgsql` (hidden inside `OmniHub.Platform.Data` with `PrivateAssets="all"`) + `Dapper` / `Dapper.AOT` + SQL-first migrations (`DbUp` or `Grate`). No EF Core on `Inventory` or `Orders`; no Generic Repositories.
- **API, Frontend & Realtime:** ASP.NET Core Minimal APIs (`TypedResults`), SignalR, YARP BFF (`OmniHub.EdgeProxy`), Native AOT (`OmniHub.PrintDaemon`), and latest **Angular** SPA (standalone components, Signals, strict TypeScript) routed per tenant at `{slug}.omnihub.com` (ADR-006).
- **Messaging & Resilience:** Wolverine (MIT) or NATS JetStream, Valkey/Redis coalescing queues, `Microsoft.Extensions.Http.Resilience` (Polly v8), `System.Threading.RateLimiting`. Avoid MediatR and AutoMapper.
- **Testing:** Integration-first ("Testing Trophy") using `xUnit`, `NetArchTest` (`OmniHub.ArchTests`), `WebApplicationFactory<Program>`, `FakeTimeProvider`, `Testcontainers` (PostgreSQL/Valkey) for backend, and **Playwright** E2E/integration tests for the Angular frontend. Test through public `*.Contracts`, HTTP, or browser UI boundaries with a fresh `TenantId` per test; reserve unit tests for pure zero-I/O logic (never mock `ITenantDbRouter`, Dapper, or shallow `HttpClient` wrappers).

## Non-Negotiable Module Rules (APOSD)
- Every bounded context has exactly **two projects**: `*.Contracts` (pure interfaces/records) and `*.Module` (all implementations `internal` except one public `*Module` registration class).
- Build **deep modules**—never create shallow pass-through Service/Manager/Repository layers.
- Modules may reference sibling `*.Contracts`, never sibling `*.Module` projects and never `OmniHub.Connectors.*`.
- Prefer application code + explicit transactions + set-based SQL CTEs over PL/pgSQL stored procedures (reserve PL/pgSQL only as an escape hatch for proven flash-sale lock bottlenecks).

## Cell-Readiness Rules (Zero-Cost Future Hardware Isolation)
1. **Every business table** (including child tables) must have a direct `tenant_id UUID NOT NULL` column.
2. **Entity IDs** must use `Guid.CreateVersion7()` (UUIDv7). Never use global `SERIAL`/`IDENTITY` for domain IDs; scope human-facing invoice/order numbers per tenant.
3. **No cross-tenant foreign keys or joins** (even for B2B catalog/order sharing).
4. **Never instantiate `NpgsqlConnection` or inject `NpgsqlDataSource` in modules**—always acquire connections/transactions through `ITenantDbRouter`.
5. **Namespace external edges by `tenant_id`:** S3 prefixes (`tenants/{tenant_id}/`), cache/coalesce keys, webhook URLs (`/webhooks/{channel}/{tenant_id}`), and print daemon handshakes.
6. **Keep `control_plane.*` separate from data-plane schemas** with zero cross-schema foreign keys.

## Built-In Engineering Skills
Invoke or apply the repo skills in `.agents/skills/` when appropriate:
- `/new-module {Name}` — Scaffold a bounded-context module pair (`*.Contracts` + `*.Module`).
- `/new-connector {Vendor} {marketplace|courier|both}` — Scaffold an isolated connector with split Polly v8 pipelines.
- `/software-design` — Apply *A Philosophy of Software Design* ("Design It Twice" & complexity/red-flag audits).
- `/data-intensive-design` — Apply *Designing Data-Intensive Applications* (concurrency, lock hierarchy, schema evolution & partial-failure audits).

## Definition of Done
Before finishing any code change, run `dotnet build` and `dotnet test` (including `OmniHub.ArchTests`).
