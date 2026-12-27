# ADR-005: Zero-Cost Cell-Readiness Invariants for Future Dedicated Hardware

**Status:** Accepted  
**Scope:** Multi-Tenancy, Database Routing, Future Hardware Isolation  
**Principles:** DDIA (Partitioning Boundaries, Logical Replication) · APOSD (Information Hiding, Avoiding Irreversible Coupling)

## Context
On Day 1, all merchants share a single PostgreSQL cluster and modular monolith to maximize velocity and minimize ops cost. However, high-volume enterprise ("whale") customers eventually require dedicated hardware for compliance or Black Friday isolation. Retrofitting multi-cell isolation into an unprepared schema is typically a multi-quarter rewrite.

## Decision
Do **not** deploy multi-cluster infrastructure, sharding proxies (Citus/Vitess), or automated live rebalancing on Day 1. Instead, enforce **six cheap cell-readiness invariants** from the first commit:

1. **Direct `tenant_id UUID NOT NULL` on every business table** (including deep child tables like `order_lines`, `inventory_cost_layers`, `shipment_parcels`) so PostgreSQL 15+ Logical Replication Row Filters (`WHERE tenant_id = 'X'`) work natively without custom ETL.
2. **UUIDv7 (`Guid.CreateVersion7()`) for all entity primary keys** and tenant-scoped counter tables for human-facing invoice/order numbers—never global `SERIAL`/`IDENTITY` sequences for domain entities.
3. **Zero cross-tenant SQL foreign keys or joins:** Tenant-to-tenant features (e.g., B2B catalog/order sharing) communicate exclusively via async event/API boundaries.
4. **Thin `ITenantDbRouter` & `ITenantStorageRouter`:** Modules never reference `Npgsql` or global connection pools directly. On Day 1 `StaticSingleCellResolver` returns `"shared-1"` in memory; later it resolves `control_plane.tenants.cell_id`.
5. **Tenant-namespaced external edges:** Prefix S3/R2 paths with `tenants/{tenant_id}/`, prefix Redis/queue keys with `{tenant_id}`, put `tenant_id` in marketplace webhook routes (`/webhooks/{channel}/{tenant_id}`), and include `tenant_id` in Local Print Daemon / scanner auth handshakes so YARP (`OmniHub.EdgeProxy`) can reroute traffic transparently.
6. **Logical `control_plane.*` vs. data-plane schema split:** Zero foreign keys crossing between `control_plane` (`tenants`, `users`, `billing`, `cell_id`) and data-plane tables (`orders`, `inventory_*`, `skus`).

## Future Graduation Runbook (When a Whale Signs)
1. Provision a dedicated cell (PostgreSQL + optional app/worker containers) running identical DbUp migrations.
2. Start live online backfill using PostgreSQL 15+ Logical Replication filtered by `WHERE (tenant_id = 'X')` and sync S3 prefix `tenants/X/`.
3. During a scheduled ~60-second maintenance window for Tenant X only: pause Tenant X writes (`503 Retry-After`), wait ~2s for replication lag to hit zero, flip `control_plane.tenants.cell_id = 'dedicated-X'`, drop the subscription, and resume traffic via YARP.
4. After a 7-day safety buffer, prune Tenant X rows from the shared database.

## Consequences & Mitigations
- **Positive:** Near-zero Day 1 complexity or cloud cost; future dedicated-hardware migration requires zero schema rewrites, zero merchant webhook reconfiguration, and zero packing-station reinstalls.
- **Trade-off:** Minor discipline required on every PR (adding `tenant_id` to child tables and resolving connections via `ITenantDbRouter`).
- **Mitigation:** Enforced automatically by `OmniHub.ArchTests` and `AGENTS.md`.
