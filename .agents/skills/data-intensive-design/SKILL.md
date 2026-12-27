---
name: data-intensive-design
description: Applies principles from Martin Kleppmann's "Designing Data-Intensive Applications" (DDIA) to design or audit schemas, PostgreSQL transactions, concurrency/locking, schema evolution, partitioning, async queues, CDC/outbox streams, and distributed failure handling. Use when designing data flows, reviewing SQL/migrations, hardening integrations, or diagnosing race conditions and scaling bottlenecks.
---

# Data-Intensive Design Skill (*Designing Data-Intensive Applications*)

Use this skill in one of two modes depending on the user's request:
- **Design Mode** (before writing migrations, queries, or async flows): Classify System of Record vs. Derived Views, lock hierarchy, load parameters, and failure modes upfront.
- **Audit / Hardening Mode** (existing SQL, workers, or integrations): Stress-test data models, PostgreSQL transactions, queue workers, and replication paths against concurrency anomalies, partial failures, and multi-tenant scaling cliffs.

---

## Audit & Design Checklist (By DDIA Pillar)

### 1. Load Parameters & Tail Latency (Ch. 1)
- **Explicit load profile:** Identify the key load parameters before designing—peak flash-sale SKU QPS, concurrent pickers, bulk import size, and outbound marketplace fan-out per `StockChanged` event.
- **Optimize for p95/p99, not averages:** Flag fan-out request paths (querying multiple connectors, services, or shards synchronously) that cause **tail-latency amplification**. Move fan-out off the synchronous request path into async queues.

### 2. Data Models, Storage & Indexing (Ch. 2–3)
- **Access-pattern alignment:** Verify every high-frequency query is backed by a targeted index matching its exact `WHERE` and `ORDER BY` clauses.
- **B-tree write locality:** Confirm entity primary keys use `Guid.CreateVersion7()` (time-ordered UUIDv7) rather than random UUIDv4 to avoid B-tree page fragmentation, and never global `SERIAL`/`IDENTITY` (preserves ADR-005 cell portability).
- **Partial & hot indexes:** Use partial indexes (`WHERE remaining_qty > 0`, `WHERE published_at IS NULL`, `WHERE status = 'ACTIVE'`) so depleted historical rows fall out of hot indexes automatically.
- **Hybrid schema discipline:** Keep query/lock/foreign-key identifiers in normalized typed columns; keep sparse channel attributes or multi-language payloads in `JSONB`.

### 3. Schema Evolution & Mixed-Version Compatibility (Ch. 4)
Zero-downtime deployments mean `App v1`, `App v2`, `ConnectorWorker`, `PrintDaemon` (Native AOT on customer PCs), and mobile WMS scanners run **mixed versions simultaneously**.
- **Backward & Forward Compatibility:** Never rename or drop columns, JSON fields, or event properties in a single deployment. Use **expand-and-contract** (add nullable/defaulted column -> dual-write/backfill -> switch readers -> drop old column in a later release).
- **Versioned Contracts:** Every `outbox_events` row, queue message, and PrintDaemon/scanner payload must include an explicit `schema_version` and ignore unknown fields gracefully on deserialization.

### 4. Replication & Read Consistency (Ch. 5)
- **Read-Your-Writes Consistency:** Operational workflows that mutate and immediately re-read state (Packing Assistant, order edits, reservation checks) **must read from primary PostgreSQL**, never from async replicas or derived search stores.
- **Monotonic Reads & Lag Tolerance:** For list/search views and dashboards reading from read replicas, Meilisearch, or ClickHouse, verify the UI and callers tolerate replication lag spikes (e.g., 5–30s+) without corrupting user decisions or jumping backward in state.

### 5. Partitioning, Skew & Noisy Neighbors (Ch. 6)
- **Tenant isolation:** Confirm every business table carries direct `tenant_id UUID NOT NULL` (enabling future PostgreSQL 15+ row-filtered logical replication per ADR-005).
- **Hot-spot mitigation:** Identify hot SKUs (flash sales) and high-volume tenants (bulk catalog imports). Ensure outbound sync queues and rate limiters partition by `(tenant_id, channel_id)` and **coalesce/debounce** rapid stock changes rather than using one global FIFO queue.
- **Table growth:** Partition unbounded append-only tables (`inventory_ledger`, `automation_execution_log`) by time (`created_at`) so retention/pruning is a metadata drop instead of vacuum-heavy `DELETE`s.

### 6. Transactions, Isolation & Concurrency Anomalies (Ch. 7)
Trace what happens when **two or more requests hit the same rows within the same millisecond** under PostgreSQL's default `READ COMMITTED`:
- **Lost Updates:** Flag any read-modify-write in application memory (`SELECT qty` -> compute in C# -> `UPDATE qty`). Replace with atomic conditional updates or explicit `SELECT ... FOR UPDATE`.
- **Write Skew:** Check multi-row invariants (e.g., reserving a bundle of 3 SKUs, validating total bin capacity, or checking active order state before mutation) and confirm the parent balance/aggregate row is locked before evaluating preconditions.
- **Deadlock Prevention:** Verify multi-row locks strictly follow OmniHub's **global lock hierarchy**:
  1. `idempotency_keys` (`INSERT ... ON CONFLICT DO NOTHING`)
  2. `inventory_balances` (`SELECT ... FOR UPDATE`, sorted `warehouse_id ASC, sku_id ASC`)
  3. `inventory_reservations`
  4. `inventory_cost_layers` (FIFO/FEFO deterministic order)
- **Lock Hold Duration:** Flag *any* external HTTP call, broker publish, or N+1 loop inside an open DB transaction. Collapse multi-table writes into set-based SQL CTEs (1–2 round-trips max, `< 5 ms` lock hold).

### 7. Unreliable Networks, Clocks, Fencing & Partial Failures (Ch. 8–9)
Assume packets drop, webhooks arrive duplicated or out of order, clocks drift, processes pause (GC/CPU starvation), and external APIs time out *after* mutating state.
- **End-to-End Idempotency:** Every mutating command, webhook, scanner scan, and carrier booking must carry a deterministic idempotency key persisted atomically with the state transition.
- **Non-Idempotent Side Effects:** Never attach blind automatic retries to billable or non-idempotent external writes (e.g., carrier label creation). Surface `UncertainTimeout` explicitly and reconcile by `idempotencyKey` before ever re-creating.
- **Clock Safety:** Never rely on `DateTime.UtcNow` wall clocks from distributed workers or mobile devices to establish causal ordering or lease safety. Use PostgreSQL monotonic `version` counters, `seq_id`, or server-assigned timestamps + tie-breaker IDs.
- **Fencing Tokens for Leases:** Whenever a background worker (outbox relay, cursor poller, `ConnectorWorker` job) holds a distributed lease, validate a monotonic **fencing token / lease epoch** on the target write so a stalled worker waking up after lease expiry cannot overwrite newer state.
- **Dual-Path Ingestion:** Never rely solely on third-party webhooks; pair with an idempotent cursor-based reconciliation poller.

### 8. Batch Processing — Imports, Reconciliation & Backfills (Ch. 10)
- **Chunked & Resumable:** Bulk catalog imports, ledger-vs-balance audits, and cell backfills must process in bounded, cursor-checkpointed batches so a crash resumes cleanly without reprocessing from scratch.
- **OLTP Protection:** Throttle batch write rates and commit per small chunk (avoiding massive single transactions) so batch jobs do not bloat PostgreSQL WAL, block autovacuum, or degrade checkout/packing latency.
- **Read-Replica Offload:** Run heavy reconciliation scans (e.g., summing `inventory_ledger` vs. `inventory_balances`) against a read replica where possible.

### 9. System of Record, Derived Data & Streams (Ch. 11–12)
- **Single Source of Truth:** Distinguish authoritative facts (PostgreSQL `inventory_ledger`, canonical orders) from derived projections (`inventory_balances`, Meilisearch, ClickHouse, external marketplace stock counts).
- **Eliminate Dual Writes:** Never write to PostgreSQL and publish to RabbitMQ/NATS/Redis in two separate uncoordinated steps. Always persist events into `outbox_events` in the same ACID commit.
- **Determinism & Replayability:** Verify every derived store or balance can be deterministically audited or rebuilt from the System of Record, and every stream consumer is idempotent under at-least-once delivery.
- **Ordering, Backpressure & Poison Pills:** Preserve per-key ordering where state transitions depend on sequence (or send latest-state coalesced snapshots with monotonic `version` checks so stale messages are discarded). Enforce bounded concurrency/backpressure on consumers, and isolate unparseable/permanently failing messages into a **Dead-Letter Queue (DLQ)** so one poison pill never wedges a tenant's queue.
- **Async Safety:** Enforce bounded `hop_count` limits and execution trace logs on event-driven automations so async feedback loops cannot cascade infinitely.

---

## Required Output Format

When auditing or designing a feature with this skill, produce:

1. **Data-Flow Classification:** Identify the **System of Record**, all **Derived Views**, the **Consistency Boundary** (what requires strong ACID / read-your-writes vs. eventual consistency and expected lag), and key **Load Parameters**.
2. **Failure-Mode & Concurrency Matrix:**
   | DDIA Category | Vulnerable Path / Scenario | Failure Under Concurrency or Partial Outage | Required Fix |
   |---|---|---|---|
3. **Verification Plan:** Specify exact `Testcontainers` PostgreSQL concurrency/deadlock tests, stub-handler timeout/retry tests, or ledger reconciliation checks required to prove the fix works.
4. If implementing changes directly, run `dotnet build` and `dotnet test` (including `OmniHub.ArchTests` and PostgreSQL integration tests) before finishing.
