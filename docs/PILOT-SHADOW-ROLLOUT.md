# OmniHub — First-Customer Pilot & Shadow-Mode Rollout Playbook

Onboarding your first merchant in **parallel (Shadow Mode)** lets you discover real-world catalog, courier, and marketplace edge cases with **zero risk of overselling or double-billed shipping labels**.

---

## 1. Architectural Design: First-Class `TenantExecutionMode`

Shadow Mode is not a scattered `if (shadowMode)` check inside connectors. It is enforced once at the **SDK outbound policy boundary** (APOSD Ch. 5 & 8 + *Secure by Design*):

- **Fail-Closed Default (`control_plane.tenants.execution_mode`):** Every new tenant starts in `TenantExecutionMode.Shadow` (`SHADOW`). If `ITenantExecutionModeResolver` cannot resolve a tenant, it fails closed to `Shadow`.
- **Zero Connector Coupling:** Individual connectors (`Vendure`, `Sandbox`, future `Allegro`/`InPost`) remain completely unaware of shadow mode.
- **Single Enforcement Boundary (`OmniHub.Connectors.Sdk`):**
  - `ExecutionModeListingPublisher` wraps any `IListingPublisher` and intercepts `PushStockAsync`, `PushPriceAsync`, and `PushTrackingAsync`, returning `ListingSyncOutcome.ShadowIntercepted` and emitting a sanitized `ShadowInterceptRecord` (zero credentials/PII).
  - `ExecutionModeCarrierGateway` wraps any `ICarrierGateway` and intercepts `CreateLabelAsync`, returning `LabelCreationOutcome.ShadowSimulated("SHADOW-...")` with **zero billable courier HTTP calls**.
- **Instant Kill Switch:** Flipping a tenant back to `Shadow` immediately freezes all outbound marketplace writes and billable courier API calls while keeping inbound order ingestion and ledger tracking running:
  ```http
  PUT /api/tenants/{tenantId}/execution-mode
  Content-Type: application/json

  { "executionMode": "Shadow" }
  ```

---

## 2. Target Pilot Customer Profile
- **Volume:** 20–200 orders/day.
- **Footprint:** 1–2 sales channels (e.g., 1 webstore + 1 marketplace), 1 warehouse, 1 parcel carrier.
- **Deal:** Free 30–60 day pilot in exchange for weekly 20-minute feedback sessions and starting in read-only Shadow Mode.

---

## 3. The 3-Stage Parallel Rollout

### Stage 1 — Pure Read-Only Shadow Mode (Week 1 · Zero Risk)
- **Tenant Mode:** `Shadow` (default on creation).
- **What runs live:** Webhook + cursor-poller order ingestion, SKU/bundle/listing mapping, `InventoryLedger` reservations, and OpenTelemetry tracing in Aspire Dashboard.
- **What is intercepted:** Outbound stock/price sync, tracking push-back, and courier label creation (logged as `ShadowInterceptRecord` without hitting external write APIs).
- **Daily 5-Minute Reconciliation Checklist:**
  1. **Order Parity:** Compare ingested order count and external IDs against the merchant's existing tool (zero missed or duplicated orders).
  2. **Unmapped Queue:** Inspect `UNMAPPED` orders to fix missing SKU/bundle/pack-multiplier mappings.
  3. **Ledger Reconciliation:** Verify `inventory_balances` matches end-of-day physical warehouse stock (`SUM(on_hand_delta) == on_hand_qty`).
  4. **Telemetry Review:** Check Aspire Dashboard (`Traces` + `Structured Logs`) for `429` rate limits, slow queries, or unexpected vendor payload shapes.

### Stage 2 — Assisted Single-Channel Cutover (Week 2 · Controlled Risk)
- Have warehouse packers fulfill **10–20 real orders/day** for a single channel/courier through OmniHub's Packing Station while keeping their existing system as fallback.
- Validate:
  - Packing Station speed (barcode scan → pick commit → label print).
  - Real courier validation errors (postal codes, parcel weights, COD) and `UncertainTimeout` reconciliation behavior.
  - VAT invoice numbering and format approved by the merchant's accountant.

### Stage 3 — Full Primary Cutover (Weeks 3–4)
1. **Disable stock sync in the merchant's legacy tool first** — never allow two systems to push stock to the same marketplace concurrently.
2. Flip the tenant to `Live`:
   ```http
   PUT /api/tenants/{tenantId}/execution-mode
   Content-Type: application/json

   { "executionMode": "Live" }
   ```
3. Monitor coalesced stock sync lag, DLQ depth (`0`), and Aspire Dashboard traces closely for the first 48 hours. If anything looks wrong, flip `executionMode` back to `Shadow` immediately.
