---
name: security-by-design
description: Applies principles from "Secure by Design" (Johnsson/Deogun/Sawano), "Threat Modeling: Designing for Security" (Shostack / STRIDE), and OWASP ASVS / API Security Top 10 to design secure-by-default modules, threat-model new features, and audit PRs for tenant isolation, auth/BFF, injection, SSRF, and secret leakage. Use when designing endpoints, auth flows, connectors, webhooks, or reviewing code for security.
---

# Security by Design Skill (*Secure by Design* + STRIDE + OWASP API)

Security must be designed in at the architecture and type level—not bolted on after implementation.

Use this skill in one of two modes depending on the user's request:
- **Design / Threat-Model Mode** (before writing code): Run Shostack's 4 Questions + STRIDE across trust boundaries and design vulnerabilities out of existence with domain primitives and fail-closed defaults.
- **Audit / Hardening Mode** (existing code or PR): Hunt for multi-tenant, auth, injection, SSRF, and secret-leakage red flags with exact file/line citations and concrete fixes.

---

## Mode A: Design & Threat-Model Mode (Shostack 4 Questions + STRIDE)

Before implementing any new endpoint, auth/BFF flow, connector, webhook, or cross-tenant boundary:

1. **Map Trust Boundaries & Assets ("What are we building?"):**
   - Identify every trust boundary (Browser → `OmniHub.EdgeProxy` → `OmniHub.Api` → PostgreSQL; External Marketplace/Courier → Webhook / `OmniHub.ConnectorWorker`).
   - Identify sensitive assets (tenant data, OAuth/API credentials, billable courier label actions, inventory balances, PII).
2. **Enumerate Threats via STRIDE ("What can go wrong?"):**
   - **S — Spoofing:** Can a caller forge `Host`, `X-Tenant-Id`, or a marketplace webhook signature?
   - **T — Tampering:** Can a caller modify prices, quantities, `hop_count`, or `inventory_ledger` rows?
   - **R — Repudiation:** Are stock adjustments, label creations, automation runs, and admin changes immutably logged with actor + tenant + timestamp?
   - **I — Information Disclosure:** Can Tenant A read Tenant B's orders/labels (BOLA), or can tokens/SQL/stack traces leak into logs, OTel spans, or HTTP responses?
   - **D — Denial of Service:** Can one tenant's flash sale, oversized JSON payload, or runaway automation rule starve other tenants?
   - **E — Elevation of Privilege:** Can a `Packer` hit `Admin` endpoints, or can a compromised connector access `OmniHub.Platform.Data`?
3. **Design Mitigations In ("What are we doing about it?"):**
   - Prefer **structural prevention** (domain primitives, fail-closed defaults, `PrivateAssets="compile"`, `OmniHub.ArchTests`) over developer discipline.
4. **Define Security Verification ("Did we do a good enough job?"):**
   - Specify exact integration/Playwright tests proving cross-tenant denial, invalid signature rejection, and auth enforcement.

---

## Mode B: Security Audit Checklist (*Secure by Design* + OWASP API Top 10)

### 1. Multi-Tenant Isolation & BOLA / IDOR (OWASP API1)
- **Red Flag:** Any SQL query (`SELECT`, `UPDATE`, `DELETE`) on a data-plane table missing `WHERE tenant_id = @TenantId`—even when querying by UUIDv7 primary key (`order_id`, `sku_id`, `invoice_id`).
- **Red Flag:** Trusting `Host` slug, route `{tenantId}`, or `X-Tenant-Id` without verifying authenticated user membership at `OmniHub.EdgeProxy`.
- **Fix:** Enforce defense in depth—validate membership at the BFF edge *and* require `tenant_id` in every SQL predicate and S3 prefix (`tenants/{tenant_id}/`).

### 2. Domain Primitives & Input Validation (*Secure by Design* Ch. 4–5)
- **Red Flag:** Passing raw unvalidated `string` or `Guid.Empty` across module boundaries for `TenantId`, slugs, currencies, barcodes, file paths, or external URLs.
- **Red Flag:** Accepting unbounded collections or quantities (e.g., 100,000 order lines in one JSON body or negative prices/quantities).
- **Fix:** Validate once at the boundary into strict domain types (`TenantId`, validated `Slug`, 3-letter ISO `Currency`, explicit max lengths/bounds) and fail closed.

### 3. Injection & Dynamic SQL Safety (OWASP ASVS V5)
- **Red Flag:** String interpolation (`$"..."`) in Dapper SQL queries, table/column names, or `ORDER BY` clauses derived from user input.
- **Fix:** Always use parameterized Dapper queries (`@Param`). For dynamic sort/filter options, map strictly through an explicit `switch` allowlist (e.g., `command.UseFefo ? "..." : "..."`).

### 4. Authentication, BFF Cookies & RBAC (ADR-006, OWASP API2/API5)
- **Red Flag:** Storing JWTs/OAuth tokens in `localStorage` or `sessionStorage`, or omitting `HttpOnly`, `Secure`, `SameSite=Lax` on session cookies.
- **Red Flag:** Endpoints missing explicit authorization/role checks (`Admin`, `Manager`, `Picker`, `Packer`, `Accountant`) or falling back to a default tenant when auth is missing.
- **Fix:** Terminate browser auth in `OmniHub.EdgeProxy` BFF with `HttpOnly` subdomain-scoped cookies, enforce explicit role policies, and fail closed (`401`/`403`).

### 5. Secrets, PII & Diagnostic Hygiene (*Secure by Design* Ch. 8–9)
- **Red Flag:** Logging or attaching OAuth tokens, `Authorization` headers, API keys, webhook secrets, or raw payment/PII payloads into structured logs, OpenTelemetry tags, `outbox_events`, or `RawDiagnosticPayload`.
- **Red Flag:** Returning raw `Exception.Message`, SQL constraint names, or stack traces in HTTP responses.
- **Fix:** Redact/omit secrets from all telemetry and diagnostic attachments (enforce 30-day TTL on `RawDiagnosticPayload`), and return sanitized `ProblemDetails` / `SafeMessage` strings to callers.

### 6. Webhooks, Connectors & SSRF Prevention (ADR-003, OWASP API7)
- **Red Flag:** Comparing webhook HMAC signatures with `==` / `string.Equals` instead of constant-time `CryptographicOperations.FixedTimeEquals`.
- **Red Flag:** Allowing user-supplied URLs (e.g., webhook callbacks, custom store URLs, image fetches) without strict HTTPS + host allowlisting and blocking loopback/private/link-local/cloud-metadata IPs (`127.0.0.0/8`, `10.0.0.0/8`, `169.254.169.254`, `::1`).
- **Red Flag:** Connectors bypassing per-tenant `PartitionedRateLimiter` or leaking vendor credentials across tenant partitions.

### 7. Dependency & Supply-Chain Hygiene
- **Red Flag:** Suppressing NuGet audit (`NU1902`/`NU1903`) or `npm audit` high/critical vulnerabilities instead of upgrading packages.
- **Fix:** Keep `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>` active so vulnerable NuGet packages break the build immediately.

---

## Required Output Format

When designing or auditing with this skill, produce:

1. **Threat & Trust-Boundary Summary** (1–2 sentences naming the key boundary and top STRIDE risk).
2. **STRIDE / Security Findings Table:**
   | Severity (`Critical` / `High` / `Medium` / `Hardening`) | STRIDE / Principle | Location | Vulnerability / Risk | Concrete Fix |
   |---|---|---|---|---|
3. **Security Verification Plan:** Specify exact cross-tenant isolation, invalid-HMAC, auth-denial, or SSRF-block tests (`Testcontainers` / `WebApplicationFactory` / Playwright).
4. If applying fixes directly, run `dotnet build` and `dotnet test` (including `OmniHub.ArchTests`) before finishing.
