# ADR-006: Angular SPA, Subdomain Tenant Routing & YARP BFF

**Status:** Accepted  
**Scope:** Web Frontend, Tenant Isolation, Edge Authentication, Operational UX  
**Principles:** APOSD (Information Hiding, Pull Complexity Downward) · DDIA (Read-Your-Writes Consistency, Cell-Aware Edge Routing)

## Context
OmniHub serves high-density daily B2B workflows—multi-channel order management, barcode-driven warehouse packing, FIFO/FEFO inventory auditing, and automation rules—across many isolated merchant tenants. The frontend architecture must:
1. Keep browser sessions, cookies, and multi-tab state strictly isolated between tenants.
2. Support future enterprise SSO (SAML/OIDC) and zero-reconfiguration dedicated-cell routing (ADR-005).
3. Respect consistency boundaries (ADR-004) and carrier partial-failure states (ADR-003) without pushing token management or retry complexity into browser code.

## Decision
Build the web interface as a single **Angular SPA** (latest Angular, standalone components, Signals, `OnPush`/zoneless-ready, strict TypeScript) served behind **`OmniHub.EdgeProxy` (YARP)** acting as a **Backend-for-Frontend (BFF)**.

### 1. Subdomain Tenant Routing (`{slug}.omnihub.com`)
- Every tenant workspace is accessed at `https://{slug}.omnihub.com`, paired with a central `https://app.omnihub.com` login and workspace-picker entry point that redirects users to their tenant subdomain.
- Reserve system subdomains (`app`, `api`, `webhooks`, `admin`, `status`, `www`, `auth`, `cdn`).
- Treat `slug` strictly as a **mutable UI/edge alias** mapped in `control_plane.tenants` to an immutable `TenantId` (UUIDv7) and `cell_id`. Never key database rows, S3 paths, PrintDaemon handshakes, or webhook URLs (`/webhooks/{channel}/{tenant_id}`) on `slug`.

### 2. BFF Authentication & Authorization via `OmniHub.EdgeProxy`
- Terminate browser authentication at `OmniHub.EdgeProxy` using `HttpOnly`, `Secure`, `SameSite=Lax` cookies scoped to the tenant's subdomain origin—**never store OAuth/JWT access tokens in `localStorage` or `sessionStorage`**.
- **Never trust the `Host` header alone:** On every request, verify that the authenticated user holds an active membership in the `TenantId` resolved from `{slug}` before forwarding to the tenant's cell (`shared-1` on Day 1, or `dedicated-X` after cell graduation).

### 3. Feature Areas & Operational UX Rules
Organize the Angular app by bounded-context feature modules:
- **Orders (OMS):** Unified multi-channel order inbox (derived search + bulk actions) and order detail view (primary PostgreSQL read-your-writes, reservation state, shipments, and automation execution log).
- **Packing & Picking Station (WMS):** Low-latency, keyboard/barcode-first screen reading primary PostgreSQL directly, connected to `OmniHub.PrintDaemon` for instant `ZPL`/`PDF` label printing. Must render `LabelCreationOutcome.UncertainTimeout` explicitly as a locked *"Reconciling with carrier…"* state so packers cannot double-click and trigger duplicate billable labels.
- **Catalog (PIM):** Products, variants, bundles/kits, cross-channel SKU mappings, pricing, and typed `channelExtensions`.
- **Inventory & Warehouses:** Warehouses, bins, live `on_hand` / `reserved` / `available` balances, FIFO/FEFO batch/expiry tracking, PO receiving, adjustments, and read-only `inventory_ledger` audit history.
- **Integrations:** Marketplace/courier onboarding (OAuth/API keys), listing sync status, replication/sync lag indicators, and failed-job / DLQ visibility.
- **Automations:** Visual `IF / THEN` rule builder, toggle controls, and per-order execution traces.
- **Settings (Control Plane):** Users, RBAC roles (Admin, Manager, Picker, Packer, Accountant), PrintDaemon pairing, API tokens, and billing.

Use **SignalR** (routed through `OmniHub.EdgeProxy` per tenant) for real-time order, packing, and label-reconciliation updates. SignalR hubs must bind tenant groups exclusively from server-resolved `ITenantContext`—never from a client-supplied `tenantId` argument.

### 4. Baseline HTTP Security Hardening (*Secure by Design*)
- Enforce fail-closed `401 Unauthorized` on any data-plane API request missing an authenticated `TenantId`.
- Serve sanitized `ProblemDetails` errors (never stack traces or SQL internals), apply baseline security headers (`X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`, `Referrer-Policy: no-referrer`), and gate OpenAPI/Scalar docs off in Production unless explicitly enabled.

## Theoretical Grounding
- **APOSD — Pull Complexity Downward (Ch. 8) & Information Hiding (Ch. 5):** Token refresh, cell routing, and tenant resolution stay inside `OmniHub.EdgeProxy`, keeping the Angular client thin and free of auth/infrastructure leakage.
- **DDIA — Read-Your-Writes Consistency (Ch. 5) & Partitioning Boundaries (Ch. 6):** Subdomain-to-cell routing at the edge makes dedicated hardware migration invisible to users, while separating operational primary-DB screens from derived search/analytics screens prevents stale-read bugs during packing.

## Consequences & Mitigations
- **Positive:** Native browser-origin session isolation per tenant; clean enterprise SSO discovery; zero-reconfiguration cell migration via YARP `Host` routing; strong XSS token protection via `HttpOnly` BFF cookies.
- **Trade-off:** Requires wildcard TLS (`*.omnihub.com`) and cross-origin redirect when a single user switches between multiple tenant workspaces.
- **Mitigation:** Automate wildcard TLS via Cloudflare/ACME; provide a fast workspace switcher via `app.omnihub.com` SSO handoff for multi-tenant operators and 3PL agencies.
