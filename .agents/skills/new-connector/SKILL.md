---
name: new-connector
description: Scaffolds a new OmniHub marketplace or courier connector under src/Connectors/ with strict APOSD information hiding, Polly v8 resilience pipelines, per-tenant rate limiting, dual-path webhook/poller ingestion (marketplaces), canonical LabelCreationOutcome + timeout reconciliation (couriers), .slnx and NetArchTest wiring, and contract tests. Use when adding a third-party marketplace, webstore, or carrier integration; do not use for core domain modules.
---

# Scaffold a New OmniHub Connector

When invoked with `/new-connector {Vendor} {marketplace|courier|both}` (e.g., `/new-connector Allegro marketplace` or `/new-connector InPost courier`):

## 1. Confirm Inputs (Only If Missing)
If the user did not specify them, infer sensible defaults or ask briefly for:
- **Vendor name** in PascalCase (e.g., `Allegro`, `Shopify`, `InPost`, `Dpd`).
- **Connector kind:** `marketplace` (`IOrderProvider` + `IListingPublisher`), `courier` (`ICarrierGateway`), or `both`.
- **Auth scheme:** OAuth2 client/tenant refresh, static API key, or HMAC-signed requests.

---

## 2. Create the Project & Enforce Dependency Hygiene
Create `src/Connectors/OmniHub.Connectors.{Vendor}/OmniHub.Connectors.{Vendor}.csproj`:

- **Allowed `ProjectReference`s ONLY:**
  - `..\OmniHub.Connectors.Sdk\OmniHub.Connectors.Sdk.csproj`
  - `..\..\Platform\OmniHub.Platform.Abstractions\OmniHub.Platform.Abstractions.csproj`
- **Allowed `PackageReference`s (via Central Package Management):**
  - `Microsoft.Extensions.Http.Resilience`
  - `System.Threading.RateLimiting`
- **Strictly Forbidden:** `Npgsql`, `Dapper`, `OmniHub.Platform.Data`, any `OmniHub.*.Module`, or any sibling `OmniHub.Connectors.*` project.

### Directory Layout Inside `OmniHub.Connectors.{Vendor}`
```text
src/Connectors/OmniHub.Connectors.{Vendor}/
├── OmniHub.Connectors.{Vendor}.csproj
├── {Vendor}ConnectorRegistration.cs        # ONLY public class (DI + Resilience wiring)
├── {Vendor}Options.cs                      # internal: platform-wide defaults ONLY (API version, timeouts, quota defaults — NEVER per-tenant store URLs/tokens!)
├── Http/
│   ├── {Vendor}JsonContext.cs              # internal [JsonSerializable] source-gen context
│   ├── {Vendor}RateLimiter.cs              # internal per-(TenantId, ChannelAccountId) PartitionedRateLimiter
│   └── VendorDtos.cs                       # internal raw vendor request/response models
├── Mapping/
│   └── {Vendor}Mapper.cs                   # internal static mappers -> Connectors.Sdk canonical types
├── {Vendor}OrderProvider.cs                # [marketplace] internal IOrderProvider (webhook + poller)
├── {Vendor}ListingPublisher.cs             # [marketplace] internal IListingPublisher (coalesced stock/price)
└── {Vendor}CarrierGateway.cs               # [courier] internal ICarrierGateway (LabelCreationOutcome)
```

---

## 3. Multi-Tenant Credential & Store Resolution (*Secure by Design* + APOSD)
- **NEVER put per-tenant store URLs, OAuth/API access tokens, or webhook secrets in global `appsettings.json` / `IOptions<T>`** — OmniHub must support unlimited stores/accounts per tenant across all tenants simultaneously.
- Always inject **`IChannelAccountConfigResolver`** from `OmniHub.Connectors.Sdk` and resolve the exact `(tenantId, channelId, channelAccountId)` `ChannelAccountConfig` dynamically per operation.
- Validate `account.BaseUrl` through **`OutboundUrlValidator.ValidateAndParse(...)`** before sending requests (prevents SSRF against cloud metadata / private ranges).
- Attach each store's auth header (`X-Shopify-Access-Token`, `Authorization: Bearer ...`) strictly on the per-request `HttpRequestMessage` so Tenant A's credentials can never bleed into Tenant B's requests.
- **Never branch on Shadow Mode inside connectors:** Shadow Mode (`TenantExecutionMode.Shadow`) is enforced uniformly at the SDK policy boundary (`ExecutionModeListingPublisher` / `ExecutionModeCarrierGateway`).

---

## 4. Implement Strict Information Hiding (APOSD Ch. 5)
- Mark **every** DTO, mapper, HTTP client, auth handler, and adapter class `internal sealed`.
- Expose **only** `public static class {Vendor}ConnectorRegistration` with `Add{Vendor}Connector(this IServiceCollection services, IConfiguration config)`.
- Use `System.Text.Json` source generation (`[JsonSourceGenerationOptions]`) in `{Vendor}JsonContext` for all vendor payload serialization—never reflection-based deserialization on bulk order or catalog feeds.
- Never leak vendor status strings, category schemas, or error codes into `OmniHub.Connectors.Sdk` types. Map vendor errors to canonical `ConnectorErrorCode` / `CarrierErrorCode` enums immediately inside `{Vendor}Mapper`.
- Preserve raw inbound vendor payloads **only** as an opaque `RawDiagnosticPayload` string/byte attachment (for 30-day troubleshooting TTL), never as structured domain properties.

---

## 4. Configure Split Polly v8 Resilience Pipelines (`Microsoft.Extensions.Http.Resilience`)
**Critical DDIA rule:** Never attach blind retry policies to non-idempotent side-effect endpoints (such as label creation on a carrier that ignores idempotency keys). Register **two distinct named HTTP clients** inside `Add{Vendor}Connector`:

1. **`"{Vendor}:Read"` (Safe / Idempotent Operations — polling, tracking, reconciliation, stock PUTs):**
   - `AddStandardResilienceHandler` with:
     - `AttemptTimeout`: 10s, `TotalRequestTimeout`: 30s.
     - `Retry`: max 3 attempts, exponential backoff with jitter, honoring `Retry-After` headers on HTTP `429` and transient `5xx`.
     - `CircuitBreaker`: vendor-isolated failure ratio (e.g., 50% over 30s, minimum 10 requests, 30s break duration).
2. **`"{Vendor}:SideEffect"` (Billable / Non-Idempotent Writes — `CreateLabelAsync`, cancellations):**
   - **Disable automatic retries (`MaxRetryAttempts = 0`)** unless the vendor guarantees native server-side idempotency keys AND you pass `idempotencyKey` in the vendor's idempotency header.
   - Keep strict `AttemptTimeout` (e.g., 15s) and per-vendor `CircuitBreaker`.
   - Catch `TimeoutRejectedException`, `TaskCanceledException` (when caller `ct` is not cancelled), and mid-stream `HttpRequestException` and translate them into `UncertainTimeout`.

---

## 5. Implement Per-Tenant Rate Limiting (`System.Threading.RateLimiting`)
Create `internal sealed class {Vendor}RateLimiter : IAsyncDisposable` wrapping a `PartitionedRateLimiter<TenantChannelKey>`:
- Partition key: `readonly record struct TenantChannelKey(TenantId TenantId, string ChannelAccountId)`.
- Use `TokenBucketRateLimiter` configured from `{Vendor}Options` (matching the vendor's documented burst and replenishment quota) so one tenant's flash sale or bulk import cannot exhaust another tenant's quota or trigger IP-level bans.
- Wire it as an outer `DelegatingHandler` (before the HTTP call) that respects caller `CancellationToken` and translates local lease denial into `RetryableFailure` with a `RetryAfter` hint rather than throwing unhandled exceptions.

---

## 6. Implement Kind-Specific Canonical Contracts (ADR-003)

### If `marketplace` (or `both`): Dual-Path Ingestion + Coalesced Sync
Implement `IOrderProvider` and `IListingPublisher` from `OmniHub.Connectors.Sdk`:
- **Webhook Path (`ParseWebhookAsync`):**
  1. Verify vendor webhook signature/HMAC using constant-time comparison (`CryptographicOperations.FixedTimeEquals`).
  2. Extract `TenantId` from route metadata (`/webhooks/{vendor}/{tenantId}`)—never trust an unverified body tenant ID.
  3. Map into canonical `CanonicalOrderEvent` carrying the deterministic idempotency key `(tenantId, channelId, externalOrderId)`.
- **Reconciliation Poller Path (`PollOrdersSinceAsync`):**
  1. Accept an opaque `SyncCursor` (timestamp + tie-breaker ID / vendor cursor token) and `CancellationToken`.
  2. Page through updated orders using the `"{Vendor}:Read"` client and map through the **exact same `{Vendor}Mapper`** used by webhooks so both paths emit identical canonical orders and idempotency keys.
  3. Return the updated `SyncCursor` only after the full page is parsed.
- **Listing Sync (`PushStockAsync` / `PushPriceAsync`):**
  - Treat "listing already ended / archived" responses from the vendor as an idempotent reconciled outcome (`ListingSyncOutcome.AlreadyEnded`), defining the error out of existence (APOSD Ch. 10).

### If `courier` (or `both`): Explicit Partial-Failure Contract
Implement `ICarrierGateway` from `OmniHub.Connectors.Sdk`:
- **`CreateLabelAsync(CanonicalShipmentRequest req, string idempotencyKey, CancellationToken ct)`** must return the canonical `LabelCreationOutcome` discriminated union/result:
  - `Created(TrackingNumber, LabelPayload, LabelFormat, CarrierReference)` — HTTP `2xx` with valid label bytes (`ZPL`/`PDF`).
  - `RejectedPermanent(CarrierErrorCode, SafeMessage)` — HTTP `4xx` validation errors (bad postal code, overweight parcel, invalid COD). Never retried.
  - `RetryableFailure(TimeSpan? RetryAfter, string Reason)` — HTTP `429`, `503`, open circuit breaker, or local rate-limit rejection (guaranteed not created).
  - `UncertainTimeout(string IdempotencyKey, string DiagnosticReason)` — network timeout or dropped connection *after* sending the request. Signals the caller/workflow to reconcile before ever creating a second billable label.
- **`ReconcileLabelAsync(TenantId tenantId, string idempotencyKey, CancellationToken ct)`:**
  - Queries the carrier by external reference / `idempotencyKey` via `"{Vendor}:Read"` and returns `Found(Created)` or `ConfirmedNotCreated` so the Temporal/outbox worker can safely decide whether to save the label or issue a fresh creation request.

---

## 7. Wire Into Solution, Worker Host & Architecture Tests
1. Register `OmniHub.Connectors.{Vendor}` under `/src/Connectors/` in `OmniHub.slnx`.
2. Call `builder.Services.Add{Vendor}Connector(builder.Configuration)` in `src/Host/OmniHub.ConnectorWorker/Program.cs` (never in `OmniHub.Api` unless strictly needed for edge webhook signature parsing via `Connectors.Sdk`).
3. Add `typeof({Vendor}ConnectorRegistration).Assembly` to `ConnectorAssemblies` in `tests/OmniHub.ArchTests/ModularMonolithBoundaryTests.cs`.

---

## 8. Add Contract, Golden-Fixture, Live-Canary & Observability Coverage (Mandatory)
Every new connector/vendor/external integration **must** ship with all of the following before it is considered done:

1. **Deterministic Contract & Failure-Mode Tests (`tests/OmniHub.Connectors.{Vendor}.Tests/`, registered in `OmniHub.slnx` under `/tests/`):**
   - **Recorded Golden Fixtures (`Fixtures/`):** Check in real, sanitized vendor JSON/XML payloads (including regional/regulatory edge cases like Romanian diacritics, B2B/fiscal fields, COD, partial refunds, and vendor error responses) and verify deserialization via `{Vendor}JsonContext` and exact mapping to canonical types.
   - **Partial-failure tests (courier/side-effect):** Assert `400` → `RejectedPermanent`, `429` (with `Retry-After`) → `RetryableFailure`, and simulated socket timeout → `UncertainTimeout` (with **zero** duplicate POST attempts sent to the stub handler).
   - **Dual-path parity test (marketplace):** Assert the same order arriving via `ParseWebhookAsync` and `PollOrdersSinceAsync` produces the identical canonical order and idempotency key.
   - **Multi-tenant & security tests:** Assert isolated hosts/tokens/webhook secrets across multiple accounts & tenants, `OutboundUrlValidator` SSRF blocking, `ToString()` secret redaction, Shadow Mode interception, and per-tenant rate-limit isolation (exhausting Tenant A does not block Tenant B).
2. **Nightly Live Sandbox Canary Tests (`[Trait("Category", "LiveSandbox")]`):**
   - Add `{Vendor}LiveSandboxCanaryTests.cs` tagged with `[Trait("Category", "LiveSandbox")]` (skipping cleanly when sandbox env vars are not set locally, executed nightly in CI) to verify real auth/token refresh, read/poll, and safe create+cancel flows against the vendor's sandbox/dev account.
3. **Observability & API Drift Signals:**
   - Pin an explicit vendor API version in `{Vendor}Options` where supported, emit structured logs/OpenTelemetry signals on upstream deprecation headers (`Deprecation`, `Sunset`, vendor-specific headers) and `RejectedPermanent`/`UncertainTimeout` outcomes, and never log tokens, secrets, or raw PII.

---

## 9. Verify Before Finishing
Run and confirm all pass with zero warnings:
```bash
dotnet build OmniHub.slnx
dotnet test tests/OmniHub.ArchTests
dotnet test tests/OmniHub.Connectors.{Vendor}.Tests
```
