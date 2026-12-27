# ADR-003: Canonical Gateway Adapters & Explicit Partial-Failure Contracts

**Status:** Accepted  
**Scope:** Marketplace Integrations, Courier Gateways, Fault Tolerance  
**Principles:** APOSD (Information Hiding, Pull Complexity Downward) · DDIA (The Trouble with Distributed Systems)

## Context
Supporting hundreds of external APIs creates two compounding risks:
1. Letting vendor-specific concepts (Allegro attribute schemas, DPD error codes, Amazon fulfillment statuses) leak into OMS/WMS causes ripple-effect rewrites whenever a partner deprecates an API.
2. Hiding *network uncertainty* behind simplistic boolean or exception-based interfaces leads to double-billed shipping labels and silently dropped orders when timeouts occur.

## Decision
Enforce a strict **Anti-Corruption Layer** at the Integration Gateway (`OmniHub.Connectors.Sdk`) using narrow canonical interfaces (`IOrderProvider`, `IListingPublisher`, `ICarrierGateway`). Translate vendor payloads immediately at the connector edge via `System.Text.Json` source generation; preserve raw payloads only as opaque 30-day diagnostic attachments.

Model **network uncertainty explicitly** in gateway return contracts and mandate **dual-path ingestion** for every marketplace:

```csharp
public abstract record LabelCreationOutcome
{
    public sealed record Created(string TrackingNumber, byte[] LabelPayload, LabelFormat Format, string CarrierRef, bool ChannelAlreadyNotified = false) : LabelCreationOutcome;
    public sealed record RejectedPermanent(CarrierErrorCode Code, string SafeMessage) : LabelCreationOutcome;
    public sealed record RetryableFailure(TimeSpan? RetryAfter, string Reason) : LabelCreationOutcome;
    public sealed record UncertainTimeout(string IdempotencyKey, string DiagnosticReason) : LabelCreationOutcome;
}
```

- **Marketplace / Webstore-Issued Labels (e.g., Allegro WzA, eMAG AWB, Amazon Buy Shipping):** When the sales channel itself issues shipping labels, that channel's connector also implements `ICarrierGateway` (using `ChannelId` + `ExternalOrderId` on `CanonicalShipmentRequest`), runs label creation through the same zero-retry `"{Vendor}:SideEffect"` pipeline, stores label bytes under `tenants/{tenant_id}/labels/`, and returns `Created(..., ChannelAlreadyNotified: true)` so OmniHub skips redundant tracking push-back.

- **Split Polly v8 Resilience Pipelines:** Use retries + jittered backoff + circuit breakers on safe/idempotent `"{Vendor}:Read"` clients, but **disable automatic retries** on non-idempotent `"{Vendor}:SideEffect"` clients (like billable label creation unless native server-side idempotency is guaranteed).
- **Reconciliation on `UncertainTimeout`:** Shift timed-out label creations into a reconciliation job (`ReconcileLabelAsync`) querying the carrier by `idempotencyKey` before ever attempting a fresh booking.
- **Dual-Path Order Ingestion:** Treat webhooks as low-latency hints only; pair every marketplace connector with an idempotent cursor-based reconciliation poller running every 1–5 minutes keyed on `(tenant_id, channel_id, external_order_id)`.
- **Connector & Webhook Security (*Secure by Design* / OWASP API7):** Verify every inbound webhook signature with `CryptographicOperations.FixedTimeEquals`, validate all outbound connector URLs through `OutboundUrlValidator` (blocking cloud-metadata/link-local IPs unconditionally and blocking plaintext HTTP / loopback / private ranges in production), and never log OAuth/API credentials.

## Theoretical Grounding
- **APOSD — Information Hiding (Ch. 5) & Pull Complexity Downward (Ch. 8):** Protocol dialects, SOAP/REST wrappers, pagination, and OAuth token refresh loops stay encapsulated inside each connector.
- **DDIA — Unreliable Networks (Ch. 8):** Networks cannot be abstracted into reliable local calls. Explicitly separating `RejectedPermanent`, `RetryableFailure`, and `UncertainTimeout` prevents duplicate billing without leaking vendor syntax.

## Consequences & Mitigations
- **Positive:** Upgrading a vendor API from v2 to v3 touches exactly one connector project; dropped webhooks self-heal automatically; double-label billing drops near zero.
- **Trade-off:** Canonical models can lag behind niche regional carrier features.
- **Mitigation:** Support typed, namespaced extension bags (`channelExtensions`) validated at the adapter edge so niche fields pass through to configuration UI without polluting core domain logic.
