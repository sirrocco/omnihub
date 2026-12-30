# ADR-007: Zero-Cost AI-Operability Readiness Invariants

**Status:** Accepted  
**Scope:** Actor Provenance, Risk Classification, Causal Tracing, Taint Boundaries, Machine-Actionable Contracts  
**Principles:** APOSD (Deep Modules, Information Hiding, Eliminate Unknown Unknowns) · DDIA (Append-Only Auditability, Causal Lineage, Derived Projections) · Secure by Design (Fail-Closed Policy, STRIDE, Prompt-Injection Isolation)

## Context
As AI agents (merchant-connected MCP agents, built-in exception healers, outbox anomaly watchdogs, and autonomous connector-repair workflows) become first-class operators of e-commerce systems, retrofitting safe AI operability onto a mutable, human-only OMS/PIM/WMS creates severe risks:
1. **Unattributed mutations & non-repudiation gaps:** If an AI agent or automation adjusts stock, cancels an order, or triggers a courier AWB, audit trails must distinguish *which* principal acted, *who* delegated authority, and *why*.
2. **Unsafe blast radius:** Exposing raw endpoints to agents without declarative risk tiers invites accidental billable label creation, fiscal invoice issuance, or mass pricing mistakes.
3. **Indirect prompt injection (STRIDE — Elevation of Privilege / Tampering):** E-commerce databases continuously ingest untrusted external text (`CustomerNote`, `ShippingAddress`, buyer messages, raw vendor webhooks, supplier documents). Mixing untrusted buyer text into privileged instruction contexts lets attackers hijack agent tools.
4. **Opaque errors & implicit state machines:** Returning free-text English exceptions or bare status strings forces agents (and UIs) to guess allowed transitions, risking duplicate shipments during `UncertainTimeout` reconciliation.
5. **Broken causal traceability:** Without `correlation_id` and `causation_id` flowing across `inventory_ledger`, `outbox_events`, `automation_execution_log`, and `security_audit_log`, neither human operators nor AI debuggers can trace *why* a stock count or order state changed.

Just as **ADR-005** achieved future dedicated-cell readiness with zero Day-1 multi-cluster infrastructure, OmniHub achieves future AI-operability readiness with **zero Day-1 LLM runtimes, vector stores, or MCP agent deployments**.

## Decision
Do **not** deploy LLM inference, vector databases, or autonomous write agents during MVP. Instead, enforce **six zero-cost structural invariants** across the platform from now on:

### 1. Dual-Identity Actor Provenance (`IOperationContext`)
- Represent every execution scope via ambient scoped `IOperationContext` (`OmniHub.Platform.Abstractions`) carrying:
  - `ActorIdentity`: `ActorType` (`Human`, `Agent`, `Automation`, `Worker`, `System`), `ActorId`, optional `OnBehalfOfUserId` (delegating human), and optional bounded `ReasonRef`.
  - `CorrelationId` (W3C trace ID or validated request correlation ID) and optional `CausationId`.
- Pull provenance downward through DI (`IOperationContext`) rather than threading pass-through actor parameters through domain commands (APOSD Ch. 7–8).
- Cryptographically bind `X-Actor-Type` and `X-On-Behalf-Of-User-Id` inside `EdgeIdentitySigner` (HMAC-SHA256) and strip client-supplied provenance headers unconditionally at `OmniHub.EdgeProxy` so callers can never spoof `Agent` or delegated identities.
- Persist `actor_type`, `actor_id`, `on_behalf_of_user_id`, `correlation_id`, and `reason_ref` / `causation_id` on append-only audit and event tables (`inventory_ledger`, `outbox_events`, `automation_execution_log`, `control_plane.security_audit_log`) via expand-only migrations.

### 2. Fail-Closed Operation Risk Classification (`OperationRiskMetadata`)
- Classify every `/api/*` endpoint explicitly alongside `RequiredPermissionMetadata` using `OperationRiskMetadata(OperationRiskTier, OperationIdempotencyMode)`:
  - **`ReadOnly`**: Pure query with zero state mutation or external side effects (`NaturallyIdempotent`).
  - **`ReversibleWrite`**: Tenant-scoped internal state mutation with no external billing or third-party write.
  - **`ExternalSideEffect`**: Triggers outbound third-party marketplace/carrier API writes or physical fulfillment side effects.
  - **`FinancialOrSecurityImpact`**: Direct fiscal/invoicing, tenant execution-mode, or RBAC/identity impact.
  - **`OperationIdempotencyMode`**: Explicitly distinguishes `NaturallyIdempotent`, `KeyedIdempotent` (requires caller `idempotencyKey`), and `NonIdempotent`.
- Enforce `OperationRiskMetadata` **fail-closed** in `OmniHub.Api` middleware (denying unclassified `/api/*` routes with `403 Forbidden`), expose `x-omnihub-risk-tier`, `x-omnihub-idempotency-mode`, `x-omnihub-idempotent`, and `x-omnihub-permission` in OpenAPI metadata, and verify full coverage in automated tests.
- Future MCP gateways and Propose-for-Approval membranes will auto-derive agent autonomy tiers and approval gates directly from this metadata—never from hand-maintained allowlists.

### 3. Machine-Actionable Errors & Operational State Affordances
- Enrich every RFC 9457 `ProblemDetails` response from `OmniHub.Api` with stable `code` (`OmniHubErrorCodes`), `retryable` (`bool`), `correlationId`, and optional `suggestedAction`—never leaking raw exception messages, SQL constraints, or stack traces.
- Surface deterministic `AllowedActions` (`OperationalAffordance`) on domain detail contracts (`OrderDetailDto`, `ShipmentDto`), explicitly marking locked states (e.g. `RECONCILING` shipments with `Blocked: true`) so both the Angular UI and future AI agents share one canonical state-machine truth.

### 4. Causal Lineage Across Outbox & Audit Streams
- Record `correlation_id`, `causation_id`, `actor_type`, and `actor_id` on `outbox_events` and `automation_execution_log`, and propagate sanitized `X-Correlation-Id` across `EdgeProxy` → `Api` and `ConnectorWorker` → `Api`.
- Every future AI derived projection (vector memory, outbox anomaly watchdogs, counterfactual rule replay, causal debugging) plugs cleanly into `outbox_events` without altering OLTP write paths (ADR-004).

### 5. Explicit Taint Classification & Centralized Diagnostic Sanitization
- Annotate untrusted buyer-authored and vendor-authored text fields on canonical contracts (`CustomerNote`, `ShippingAddress`, `CancelReason`, `RawDiagnosticPayload`, parcel `Contents`, shipment `Notes`) with `[UntrustedExternalText(source)]` (zero hot-path runtime cost).
- Route all diagnostic text, shadow-mode summaries, and cross-module diagnostic exports through a single pure `DiagnosticSanitizer` (`OmniHub.Platform.Abstractions`) that strips control characters, bounds length, redacts secrets/tokens/JWTs, and masks PII when requested.
- Future AI readers inspecting `[UntrustedExternalText]` fields must execute in a **Quarantined Reader** (zero write tools, strict schema-validated extraction only) to neutralize indirect prompt injection.

### 6. Composed Read-Only Causal Diagnostic Snapshot
- Expose a read-only, PII-scrubbed, per-section RBAC-gated diagnostic composition endpoint (`GET /api/diagnostics/orders/{orderId}`) in `OmniHub.Api` (strictly scoped by `ITenantContext` + `OrdersRead` + `OperationRiskTier.ReadOnly`, with fail-closed per-section permission gating for `OrdersPack`, `InventoryRead`, and `AutomationsManage`, reading only via sibling `*.Contracts`).
- Assembles order state + shipment-reconciled `AllowedActions`, separated/redacted untrusted fields, permitted sibling timelines (`Shipments`, `InventoryLedger`, `AutomationExecutionLog`), and explicit `RedactedSections` in one call—serving human support, Shadow-mode pilot debugging, and future AI SRE/ops agents identically.

## Future Graduation Path (Post-MVP, Zero Rewrites)
1. **Per-Request `ProposeForApproval` / Dry-Run Membrane:** Generalize `TenantExecutionMode.Shadow` (`ExecutionModePolicy`) from tenant-wide to per-request execution intent backed by `OperationRiskMetadata`, computing deterministic blast-radius diffs before human or budget-gated commit.
2. **Scoped Agent Principals & Trust Dials:** Issue non-human Agent credentials in `ControlPlane` with `ActorType = Agent`, delegated `OnBehalfOfUserId`, `TenantPermissions`, and quantitative caps (max price delta %, max stock delta, max hourly AWB/refund spend).
3. **Self-Healing Connectors & Semantic Exception Healers:** Subscribe to `RejectedPermanent(InvalidAddress)`, `UNMAPPED` orders, deprecation telemetry, and nightly `[Trait("Category", "LiveSandbox")]` canaries using sanitized fixtures and `OmniHub.ArchTests`.
4. **AI Derived Projections & Agentic Commerce Channel:** Subscribe tenant-partitioned outbox watchdogs (COD risk, FIFO margin bleed, silent sync blackouts), NL-to-deterministic automation compilers with counterfactual replay, and an `AgenticStorefront` channel adapter without touching OLTP modules.

## Theoretical Grounding
- **APOSD — Deep Modules (Ch. 4), Pull Complexity Downward (Ch. 8), Eliminate Unknown Unknowns (Ch. 2):** Ambient `IOperationContext` eliminates pass-through parameter sprawl; declarative `OperationRiskMetadata` and `OperationalAffordance` turn implicit operational rules into explicit, inspectable contracts.
- **DDIA — Schema Evolution (Ch. 4) & Derived Data (Ch. 11–12):** All schema additions are strictly expand-only (`ADD COLUMN IF NOT EXISTS` with safe defaults) for zero-downtime rolling upgrades and full ledger immutability; causal columns enable deterministic replay and derived AI consumers.
- **Secure by Design & STRIDE:** Fail-closed endpoint risk enforcement, HMAC-bound actor claims, centralized secret/PII redaction, and compile-time `[UntrustedExternalText]` taint markers defend against spoofing, repudiation, information disclosure, and indirect prompt injection structurally rather than by convention.

## Consequences & Mitigations
- **Positive:** Near-zero Day-1 runtime/cost overhead (zero LLM calls, zero extra infrastructure); immediate operational value for Shadow-mode pilot debugging and auditability; future MCP/Agent/AIOps capabilities attach cleanly to existing contracts and security boundaries.
- **Trade-off:** Every new `/api/*` endpoint must declare `OperationRiskMetadata` alongside `RequiredPermissionMetadata`, and new buyer/vendor free-text fields must carry `[UntrustedExternalText]`.
- **Mitigation:** Enforced automatically by `OmniHub.Api` fail-closed middleware, `OmniHub.ArchTests`, and `OmniHub.E2E.Tests`.
