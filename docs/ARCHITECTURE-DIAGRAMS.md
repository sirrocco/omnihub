# OmniHub — Architectural Flow Diagrams

Visual reference of OmniHub's core runtime flows across ADRs 001–006.

---

## 1. System Topology & Cell-Ready Boundaries (ADR-001, ADR-005, ADR-006)

```mermaid
flowchart LR
    Browser["Browser SPA ({slug}.omnihub.com)"] --> Edge["OmniHub.EdgeProxy (YARP BFF)"]
    Edge -->|"Validate Cookie + Resolve Cell"| Api["OmniHub.Api (Modular Monolith)"]

    subgraph ApiModules["OmniHub.Api Bounded Contexts"]
        CP["ControlPlane.Module"]
        CAT["Catalog.Module"]
        INV["Inventory.Module"]
        ORD["Orders.Module"]
        AUT["Automation.Module"]
        INVG["Invoicing.Module"]
        HUB["SignalR OperationsHub"]
    end

    Api --> ApiModules
    CP --> PGCP[("PostgreSQL: control_plane.*")]
    CAT & INV & ORD & AUT & INVG -->|"ITenantDbRouter (shared-1)"| PGDP[("PostgreSQL: Data Plane + outbox_events")]

    PGDP -->|"Outbox / CDC Relay"| Valkey[("Valkey Coalescing Queues")]
    Valkey --> Worker["OmniHub.ConnectorWorker"]

    subgraph Connectors["Isolated Connectors (Zero DB Access)"]
        VND["Vendure (Webstore + GraphQL)"]
        SBX["Sandbox / Allegro / Shopify"]
        CAR["InPost / DPD / Carrier Gateways"]
    end

    Worker --> Connectors
    Connectors -->|"Webhooks / Polling"| Api
```

---

## 2. Order Intake, Bundle Expansion & Exception Queues (ADR-001, ADR-002)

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

## 3. Inventory Ledger 4-Step Lock Hierarchy & Transactional Outbox (ADR-002)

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

## 4. Shipping Label Creation: Direct Courier vs. Webstore-Issued & Timeout Reconciliation (ADR-003)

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

## 5. Flash-Sale Outbound Stock Coalescing & Derived Projections (ADR-004)

```mermaid
flowchart LR
    Burst["Flash Sale: 10 StockChanged Events in 2s (v1..v10)"] --> Outbox[("outbox_events")]
    Outbox --> Relay["Outbox Relay"]

    Relay --> Coalesce["Per-(tenant_id, channel_id) Coalescer (Latest Version Wins)"]
    Coalesce -->|"1 Single Call (v10 qty)"| RateLimit["Per-Tenant PartitionedRateLimiter"]
    RateLimit -->|"PushStockAsync"| Market["Marketplace / Vendure API"]
    Market -->|"410 Gone / ENTITY_NOT_FOUND"| Ended["AlreadyEnded (Clean No-Op)"]

    Relay -->|"Async Projection"| Search[("Meilisearch / OpenSearch (Post-MVP)")]
    Relay -->|"Async Projection"| Olap[("ClickHouse Analytics (Post-MVP)")]
```

---

## 6. Order Lifecycle & Returns State Machine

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
