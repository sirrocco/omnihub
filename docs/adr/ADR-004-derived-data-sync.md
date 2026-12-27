# ADR-004: Derived-Data Projections & Coalescing Per-Tenant Sync Queues

**Status:** Accepted  
**Scope:** Async Sync, Multi-Tenant Isolation, Search, Analytics, Workflow Automation  
**Principles:** DDIA (Derived Data, Partitioning & Hot Spots) · APOSD (General-Purpose Modules, Pulling Complexity Downward, Eliminating Unknown Unknowns)

## Context
Running full-text order search, margin analytics, and outbound marketplace syncs directly off transactional PostgreSQL creates performance cliffs. During flash sales, one tenant selling 50 units/minute of a single SKU across 10 marketplaces generates 500 outbound API calls, tripping rate limits and starving smaller tenants in shared worker queues. Tenant-configured `IF/THEN` automation rules also risk infinite event loops and opaque side effects.

## Decision
Treat **Meilisearch/OpenSearch** (order/SKU search), **ClickHouse** (profitability and picker KPIs), and **all external marketplace stock/price listings** as **derived data projections** fed asynchronously from PostgreSQL via `outbox_events` / WAL CDC.

Govern asynchronous execution with three mechanisms:
1. **Per-`(tenant_id, channel_id)` Fair-Scheduled Queues & Rate Limiters:** Isolate tenants and channels so a bulk catalog import or flash sale for Tenant A never delays Tenant B's shipping labels.
2. **Coalescing / Debounced Sync Keys:** Key outbound stock/price updates by `coalesce_key` (`stock:{tenant_id}:{warehouse_id}:{sku_id}` -> `(tenant_id, channel_id, listing_id)`). Multiple `StockChanged` events arriving inside a 2–5 second debounce window in Valkey/Redis collapse into a single latest-state outbound API call.
3. **Bounded, Traceable Automation Execution:** Run tenant `IF/THEN` rules inside a general-purpose durable workflow engine (e.g., Temporal .NET SDK) with a mandatory `hop_count` header (hard cap of 5 hops), cycle detection, per-tenant execution quotas, and an immutable `automation_execution_log` visible on every order timeline.

## Theoretical Grounding
- **DDIA — Partitioning (Ch. 6) & Derived Data (Ch. 11–12):** Separating OLTP writes from search, OLAP, and outbound sync lets any derived store or marketplace listing be rebuilt deterministically from ledger state without risking core write latency.
- **APOSD — General-Purpose Modules (Ch. 6), Pull Complexity Downward (Ch. 8), Unknown Unknowns (Ch. 2):** OMS simply emits `StockChanged` while rate-limiting and debouncing live downward in the sync engine. Explicit hop caps and execution traces keep async flows debuggable.

## Consequences & Mitigations
- **Positive:** Predictable API quota consumption during peak sales; zero noisy-neighbor stalls; clear audit trace when a merchant rule misfires.
- **Trade-off:** Search indexes and external marketplace counts are eventually consistent (1–5s behind PostgreSQL).
- **Mitigation:** Operational screens requiring read-your-writes consistency (Packing Assistant, order edits, stock checks) read directly from PostgreSQL; list/search views and dashboards read from derived stores with monitored replication lag.
