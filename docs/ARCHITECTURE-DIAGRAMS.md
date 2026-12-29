# OmniHub — Architectural Flow Diagrams

> **Interactive Explorer:** Open [architecture-explorer.html](architecture-explorer.html) in your browser for a clickable, step-by-step visual map of every project, module, PostgreSQL table, and runtime data flow.
>
> Grounded in ADRs [001](adr/ADR-001-modular-monolith.md)–[006](adr/ADR-006-frontend-tenant-routing.md). Keep this document and `architecture-explorer.html` updated whenever modules, connectors, or infrastructure wiring change.

---

## 1. System Topology & Cell-Ready Boundaries (ADR-001, ADR-005, ADR-006)

```mermaid
flowchart LR
    Browser["Angular SPA\n(omnihub-web · {slug}.omnihub.com)"]
    Edge["OmniHub.EdgeProxy\n(YARP BFF · :5000)"]
    Api["OmniHub.Api\n(Modular Monolith · :5001)"]

    Browser -->|"HTTPS + HttpOnly Cookie\n(Dev: ng proxy -> :5001)"| Edge
    Edge -->|"HMAC-Signed X-Tenant-Id\n+ X-Tenant-Slug"| Api

    subgraph ApiModules["OmniHub.Api Bounded Contexts"]
        CP["ControlPlane.Module\n(Tenants, Users, ExecutionMode,\nDataProtection Keys)"]
        CAT["Catalog.Module\n(SKUs, Bundles, Channel Listings)"]
        INV["Inventory.Module\n(Balances, Reservations,\nFIFO/FEFO Ledger, Outbox)"]
        ORD["Orders.Module\n(Intake, Picking, RMA)"]
        SHP_MOD["Shipping.Module\n(Shipments, Parcels, Label Storage)"]
        INT["Integrations.Module\n(Channel Accounts, Encrypted Creds,\nSync Jobs)"]
        AUT["Automation.Module\n(IF/THEN Rules, Execution Log)"]
        INVG["Invoicing.Module\n(Tenant-Scoped Counters, Invoices)"]
        HUB["SignalR OperationsHub\n(/hubs/operations)"]
        IWE["InternalWorkerEndpoints\n(/internal/worker/*)"]
    end

    Api --> ApiModules

    CP --> PGCP[("PostgreSQL 16\ncontrol_plane.*")]
    CAT & INV & ORD & SHP_MOD & INT & AUT & INVG -->|"ITenantDbRouter (shared-1)\nNpgsql hidden in Platform.Data"| PGDP[("PostgreSQL 16\nData Plane + outbox_events")]

    subgraph WorkerHost["OmniHub.ConnectorWorker (:5002 · Zero DB Access)"]
        WH["Webhook Receiver\n(/webhooks/{ch}/{tid}/{acct})"]
        SJW["SyncJobWorker\n(Polls every 2s)"]
        OSW["OutboxStockSyncWorker\n(Polls every 3s)"]
        SDW["ShipmentDispatchWorker\n(Create / Reconcile / Cancel)"]
        COAL["StockSyncCoalescer\n(In-Memory Today)"]
    end

    IWE <-->|"HTTPS + X-OmniHub-Worker-Key"| WorkerHost
    OSW --> COAL
    COAL -.->|"Planned (ADR-004):\nDistributed Debounce Queue"| Valkey[("Valkey 8 (:6379)\nProvisioned · Not Yet Wired")]

    subgraph Connectors["Isolated Connectors (Connectors.Sdk)"]
        SHP["Shopify\n(REST + Webhooks)"]
        VND["Vendure\n(GraphQL + Webhooks)"]
        FAN["FAN Courier\n(API v2 · Standard / COD / FANbox)"]
        SBX["Sandbox\n(Mock Marketplace + Carrier)"]
    end

    WorkerHost --> Connectors
    Edge -->|"POST /webhooks/*"| WH
    Connectors <-->|"Polly v8 Read / SideEffect\n+ Per-Tenant Rate Limits"| Ext["External Marketplaces\n& Couriers"]
    Api -.->|"OTLP gRPC (:4317)"| Aspire["Aspire Dashboard (:18888)"]
```

---

## 2. Project & PostgreSQL Ownership Map

Every bounded context is split into `*.Contracts` (public interfaces/DTOs) and `*.Module` (all implementations `internal` except one public registration class). Enforced by `OmniHub.ArchTests`.

| Layer | Project | Responsibility | Owned PostgreSQL Tables |
|---|---|---|---|
| **Frontend** | `src/Web/omnihub-web` | Angular SPA (Orders, Packing Station, Catalog, Inventory, Integrations, Automations) | — |
| **Edge / BFF** | `src/Host/OmniHub.EdgeProxy` | Subdomain routing, `HttpOnly` BFF cookie auth, strips untrusted headers, HMAC-signs `X-Tenant-Id` | — |
| **Core Host** | `src/Host/OmniHub.Api` | Minimal API composition root, SignalR `OperationsHub`, `InternalWorkerEndpoints`, Scalar OpenAPI, OTel | — |
| **Worker Host** | `src/Host/OmniHub.ConnectorWorker` | Stateless webhook receiver, `SyncJobWorker`, `OutboxStockSyncWorker`, `StockSyncCoalescer` | **None** (HTTP-only via `CoreApiClient`) |
| **Control Plane** | `ControlPlane.Contracts` / `.Module` | Tenants, slugs, `cell_id`, `execution_mode` (`Shadow`/`Live`), users, DataProtection XML ring | `control_plane.tenants`, `control_plane.users`, `control_plane.data_protection_keys` |
| **Catalog (PIM)** | `Catalog.Contracts` / `.Module` | Master SKUs, 1-level bundles, channel listing mappings & pack multipliers | `catalog_skus`, `catalog_bundle_components`, `catalog_channel_listings` |
| **Inventory (WMS)** | `Inventory.Contracts` / `.Module` | ACID balances, reservations, FIFO/FEFO cost layers, immutable ledger, transactional outbox | `idempotency_keys`, `inventory_balances`, `inventory_reservations`, `inventory_cost_layers`, `inventory_ledger`, `outbox_events` |
| **Orders (OMS)** | `Orders.Contracts` / `.Module` | Idempotent order intake, resolved leaf lines, pick commits, cancellations, returns (RMA) | `orders`, `order_lines`, `order_resolved_lines`, `order_pick_commits` |
| **Shipping** | `Shipping.Contracts` / `.Module` | Multi-carrier shipments, parcel rows, idempotent label creation, timeout reconciliation state, tenant-isolated PDF/ZPL label storage, AWB cancellation | `shipments`, `shipment_parcels` |
| **Integrations** | `Integrations.Contracts` / `.Module` | Channel account onboarding, encrypted secrets (DataProtection), listing/order sync job queue | `channel_accounts`, `integration_sync_jobs` |
| **Automation** | `Automation.Contracts` / `.Module` | Custom order statuses, `IF/THEN` rules with loop guard (`hopCount < 5`), execution audit log | `automation_custom_statuses`, `automation_rules`, `automation_execution_log` |
| **Invoicing** | `Invoicing.Contracts` / `.Module` | Gapless tenant-scoped invoice number counters and issued invoices | `invoicing_counters`, `invoicing_invoices` |
| **Platform** | `Platform.Abstractions` / `.Data` / `.Messaging` | `TenantId`, `ITenantDbRouter` (hides `Npgsql` via `PrivateAssets="all"`), DbUp migrator, messaging primitives | — |
| **Connectors** | `Connectors.Sdk`, `.FanCourier`, `.Shopify`, `.Vendure`, `.Sandbox` | Canonical `IOrderProvider`, `IListingPublisher`, `IListingCatalogProvider`, `ICarrierGateway`, split Polly v8 pipelines | **None** |

---

## 3. Worker Sync, Webhooks & Outbox Relay (`OmniHub.Api` ↔ `OmniHub.ConnectorWorker`)

`OmniHub.ConnectorWorker` never connects to PostgreSQL directly. All state reads/writes flow through authenticated `/internal/worker/*` HTTP endpoints on `OmniHub.Api`.

```mermaid
sequenceDiagram
    participant Ext as Marketplace (Shopify / Vendure)
    participant Worker as OmniHub.ConnectorWorker
    participant Api as OmniHub.Api (/internal/worker/*)
    participant DB as PostgreSQL (Data Plane)
    participant UI as Angular SPA (SignalR)

    rect rgb(235, 245, 255)
        Note over Ext,UI: Flow A — Inbound Webhook
        Ext->>Worker: POST /webhooks/{channel}/{tenantId}/{accountId}
        Worker->>Api: GET /internal/worker/accounts/{tid}/{ch}/{acct}
        Api-->>Worker: Resolved credentials + webhookSecret
        Worker->>Worker: Verify HMAC (FixedTimeEquals) & parse order
        Worker->>Api: POST /internal/worker/orders/ingest
        Api->>DB: IngestOrder -> Catalog -> Inventory Reserve
    end

    rect rgb(240, 252, 240)
        Note over Ext,UI: Flow B — Background Listing / Order Sync Job
        Worker->>Api: POST /internal/worker/sync-jobs/claim (every 2s)
        Api->>DB: Claim next PENDING row in integration_sync_jobs
        Api-->>Worker: ClaimedSyncJobDto
        loop Paginated Fetch (up to 200 pages)
            Worker->>Ext: FetchListingsPageAsync / FetchOrdersAsync
            Worker->>Api: Import listings or ingest orders
            Worker->>Api: PUT /internal/worker/sync-jobs/{tid}/{jobId}/progress
            Api->>UI: SignalR "ListingSyncProgress" (tenant:{tid})
        end
    end

    rect rgb(255, 248, 235)
        Note over Ext,UI: Flow C — Outbound Stock Sync (Shadow-Safe)
        Worker->>Api: POST /internal/worker/outbox/fetch (every 3s)
        Api->>DB: Read unpublished StockChanged from outbox_events
        Worker->>Api: GET listings for SKU + GET tenant execution-mode
        Worker->>Worker: StockSyncCoalescer (latest version wins per listing)
        alt Tenant ExecutionMode == Shadow
            Worker->>Worker: Intercept & log PushStock (Zero external writes)
        else Tenant ExecutionMode == Live
            Worker->>Ext: PushStockAsync (rate-limited per tenant)
        end
        Worker->>Api: POST /internal/worker/outbox/ack
    end
```

---

## 4. Order Intake, Bundle Expansion & Exception Queues (ADR-001, ADR-002)

```mermaid
sequenceDiagram
    participant Ch as Marketplace / Webstore
    participant Ord as Orders.Module (IOrderIntake)
    participant Cat as Catalog.Module (ICatalogService)
    participant Inv as Inventory.Module (IInventoryLedger)
    participant Aut as Automation.Module (IAutomationEngine)

    Ch->>Ord: IngestAsync(tenantId, channelId, externalOrderId, lines)
    Ord->>Ord: INSERT orders ON CONFLICT DO NOTHING
    alt Already Ingested
        Ord-->>Ch: IngestOrderResult(AlreadyIngested: true)
    else New Order
        Ord->>Ord: Persist raw order_lines (never drop an order)
        Ord->>Cat: ResolveChannelLinesAsync(channelId, lines)
        Cat-->>Ord: LeafLines (pack_multiplier + 1-level bundles) + UnmappedSkus
        alt Has Unmapped SKUs
            Ord->>Ord: Set status = UNMAPPED
            Ord-->>Ch: IngestOrderResult(status: UNMAPPED)
        else All SKUs Mapped
            Ord->>Inv: ReserveAsync(orderId, warehouseId, sortedLeafLines)
            alt Sufficient Stock
                Inv-->>Ord: ReservationResult(Succeeded: true)
                Ord->>Ord: Set status = RESERVED
                Ord->>Aut: EvaluateTriggerAsync("OrderReserved", hopCount: 0)
                Aut-->>Ord: ExecutedActions (halted if hopCount >= 5)
                Ord-->>Ch: IngestOrderResult(status: RESERVED)
            else Insufficient Stock
                Inv-->>Ord: ReservationResult(Succeeded: false)
                Ord->>Ord: Set status = BACKORDERED
                Ord-->>Ch: IngestOrderResult(status: BACKORDERED)
            end
        end
    end
```

---

## 5. Inventory Ledger 4-Step Lock Hierarchy & Transactional Outbox (ADR-002)

```mermaid
flowchart TD
    Start["Mutating Command (Receive / Reserve / Release / CommitPick / Return)"] --> S1["1. Lock idempotency_keys (INSERT ... ON CONFLICT DO NOTHING)"]
    S1 -->|"Already Claimed"| Idem["Return Clean Idempotent Result (No-Op)"]
    S1 -->|"Claimed"| S2["2. Lock inventory_balances (SELECT ... FOR UPDATE ORDER BY warehouse_id ASC, sku_id ASC)"]
    S2 --> S3["3. Lock inventory_reservations (Active order rows)"]
    S3 --> S4["4. Lock inventory_cost_layers (FIFO: received_at ASC | FEFO: expiry_date ASC)"]
    S4 --> Commit["Single ACID Commit (< 5 ms, Zero External HTTP)"]

    subgraph AtomicWrite["Committed Together in One Transaction"]
        B["Update inventory_balances (CHECK non-negative)"]
        L["Append inventory_ledger (Immutable Trigger)"]
        O["Insert outbox_events (StockChanged + coalesce_key)"]
    end

    Commit --> AtomicWrite
```

---

## 6. Shipping Label Creation & Timeout Reconciliation (ADR-003)

```mermaid
sequenceDiagram
    participant UI as Packing Station (Angular)
    participant API as OmniHub.Api / Worker
    participant GW as ICarrierGateway (Courier or Webstore)
    participant ST as ITenantStorageRouter (S3/R2)
    participant PUB as IListingPublisher (Webstore)

    UI->>API: Create Shipping Label (idempotencyKey)
    API->>GW: CreateLabelAsync(request, idempotencyKey) via SideEffect Client (0 Retries)

    alt 2xx Created
        GW-->>API: Created(tracking, bytes, format, channelAlreadyNotified)
        API->>ST: Save label at tenants/{tenantId}/labels/{orderId}
        alt channelAlreadyNotified == false (Direct Courier)
            API->>PUB: PushTrackingAsync(externalOrderId, carrier, tracking)
        else channelAlreadyNotified == true (Webstore-Issued Label)
            Note over API,PUB: Skip redundant PushTrackingAsync
        end
        API-->>UI: Label Ready + Tracking (via HTTP / SignalR)
    else 4xx RejectedPermanent
        GW-->>API: RejectedPermanent(code, safeMessage)
        API-->>UI: Show Validation Error (Never Retried)
    else 429 / 503 RetryableFailure
        GW-->>API: RetryableFailure(retryAfter)
        API-->>UI: Prompt Safe Retry After Delay
    else Network Timeout / Socket Drop
        GW-->>API: UncertainTimeout(idempotencyKey)
        API-->>UI: Lock Create Button ("Reconciling with carrier...")
        API->>GW: ReconcileLabelAsync(idempotencyKey) via Read Client (With Retries)
        alt Found
            GW-->>API: Found(Created)
            API->>ST: Save recovered label bytes
            API-->>UI: SignalR Push -> Label Ready (Zero Double-Billing)
        else ConfirmedNotCreated (404)
            GW-->>API: ConfirmedNotCreated
            API-->>UI: Unlock Button for Fresh Attempt
        end
    end
```

---

## 7. Valkey & Derived Data Sync — Current vs. Target State (ADR-004)

| Component | Current State (Implemented) | Target State (ADR-004 / Scale) |
|---|---|---|
| **Stock Coalescing** | In-memory `StockSyncCoalescer` (`ConcurrentDictionary`) inside a single `OmniHub.ConnectorWorker` process, keyed by `stock:{tenantId}:{channelId}:{accountId}:{listingId}` | **Valkey 8** distributed coalescing queues with 2–5s debounce window so multiple `ConnectorWorker` replicas collapse flash-sale bursts safely |
| **Per-Tenant Rate Limiting** | In-memory `PartitionedRateLimiter` per connector (`ShopifyRateLimiter`, `VendureRateLimiter`, `SandboxRateLimiter`) | Distributed fair-scheduled per-`(tenant_id, channel_id)` token buckets backed by Valkey |
| **Derived Search & Analytics** | Direct PostgreSQL queries on `shared-1` | Async outbox projections to **Meilisearch / OpenSearch** (order/catalog search) and **ClickHouse** (BI analytics) |

```mermaid
flowchart LR
    Burst["Flash Sale: 10 StockChanged Events in 2s (v1..v10)"] --> Outbox[("PostgreSQL\noutbox_events")]
    Outbox --> Relay["OutboxStockSyncWorker\n(Polls every 3s)"]

    Relay --> Coalesce["StockSyncCoalescer\nToday: In-Memory ConcurrentDictionary\nTarget: Valkey 8 Distributed Queue"]
    Coalesce -->|"1 Single Call (v10 qty)"| Mode{"ExecutionMode?"}
    Mode -->|"Shadow"| Log["Intercept & Audit Log"]
    Mode -->|"Live"| RateLimit["Per-Tenant PartitionedRateLimiter"]
    RateLimit -->|"PushStockAsync"| Market["Shopify / Vendure / Marketplace API"]
    Market -->|"410 Gone / ENTITY_NOT_FOUND"| Ended["AlreadyEnded (Clean No-Op)"]

    Relay -.->|"Planned Async Projection"| Search[("Meilisearch / OpenSearch")]
    Relay -.->|"Planned Async Projection"| Olap[("ClickHouse Analytics")]
```

---

## 8. Order Lifecycle & Returns State Machine

```mermaid
stateDiagram-v2
    [*] --> NEW: IngestAsync
    NEW --> UNMAPPED: Missing SKU Mapping
    NEW --> BACKORDERED: Insufficient Available Stock
    NEW --> RESERVED: Stock Reserved Atomically

    UNMAPPED --> RESERVED: SKU Mapped + Re-Reserved
    BACKORDERED --> RESERVED: Stock Replenished + Reserved

    RESERVED --> CANCELLED: CancelAsync (Releases Reserved Stock)
    RESERVED --> PACKED: All Lines Picked (FIFO/FEFO Deducted)
    PACKED --> SHIPPED: Label Created + Tracking Attached

    SHIPPED --> RETURN_SELLABLE: RMA Sellable (Restock + Cost Layer)
    SHIPPED --> RETURN_DAMAGED: RMA Damaged (Quarantined, No Stock Inflation)
```
