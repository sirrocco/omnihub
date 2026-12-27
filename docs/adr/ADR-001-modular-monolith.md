# ADR-001: Modular Monolith Core with Isolated Integration Workers

**Status:** Accepted  
**Scope:** System Topology, Service Boundaries, Deployment Model  
**Principles:** APOSD (Together vs. Apart, Deep Modules) · DDIA (Single Consistency Boundary)

## Context
An e-commerce operating system combining PIM, OMS, and WMS must simultaneously solve two conflicting workloads:
1. **Tightly coupled transactional invariants:** Accepting an order, expanding product bundles, reserving bin-level stock, and emitting fulfillment events must stay strictly consistent. Splitting PIM, OMS, and WMS into separate networked microservices forces distributed transactions or complex compensating sagas for every order.
2. **Volatile external I/O:** Communicating with 300+ marketplaces and 150+ parcel carriers introduces unpredictable latency, third-party outages, OAuth rotations, and frequent schema breaking changes.

## Decision
Deploy the core business domains (**ControlPlane**, **PIM/Catalog**, **OMS/Orders**, **Inventory**, **WMS**, and **Automation**) as a **single Modular Monolith** (`OmniHub.Api`) backed by one transactional PostgreSQL cluster, enforcing strict internal module boundaries through:
- **Two-project module convention:** Every bounded context consists of `OmniHub.{Name}.Contracts` (pure public interfaces, canonical commands/DTOs, and events) and `OmniHub.{Name}.Module` (all implementations `internal` except one public static `{Name}Module` registration class).
- **Compile-time & CI enforcement:** `Npgsql` is hidden inside `OmniHub.Platform.Data` (`PrivateAssets="all"`). `OmniHub.ArchTests` enforces zero cross-module internal references, zero vendor leakage, and zero cross-module SQL table access.

Isolate all third-party marketplace, webstore, accounting, and courier integrations into a **stateless Integration Worker Fleet** (`OmniHub.ConnectorWorker`) communicating with the core exclusively via durable queues and canonical contracts.

### Project Dependency Matrix
| Project Category | Allowed References | Strictly Forbidden |
|---|---|---|
| `*.Contracts` | `Platform.Abstractions` only | Any `*.Module`, `Platform.Data`, `Npgsql`, `Dapper`, ASP.NET Core |
| `*.Module` (Data Plane) | Own `*.Contracts`, sibling Data-Plane `*.Contracts`, `Platform.*` | Sibling `*.Module`, `Connectors.*`, direct `Npgsql` |
| `ControlPlane.Module` | `ControlPlane.Contracts`, `Platform.*` | All Data-Plane `*.Module` / `*.Contracts`, `Connectors.*` |
| `Connectors.*` | `Connectors.Sdk`, `Platform.Abstractions` | `Platform.Data`, `Npgsql`, `Dapper`, any `*.Module`, sibling `Connectors.*` |
| `OmniHub.ConnectorWorker` | `Connectors.*`, `Platform.Messaging`, `*.Contracts` | `Platform.Data`, any `*.Module` |

## Theoretical Grounding
- **APOSD — Together vs. Apart (Ch. 9):** Components that share invariants and change together belong in one execution boundary. Separating order intake from stock reservation increases cognitive load and creates shallow RPC wrappers without reducing complexity.
- **DDIA — Distributed Transactions & Consensus (Ch. 7 & 9):** Single-node ACID transactions eliminate whole classes of partial-failure bugs (orphaned reservations, split-brain order states) that require expensive coordination protocols across microservices.

## Consequences & Mitigations
- **Positive:** Zero OMS-to-WMS stock sync drift; atomic refactors across domain boundaries; a failing courier API cannot exhaust core web-server threads or DB connections.
- **Trade-off:** A poorly written reporting query or runaway module inside the monolith can impact neighboring core modules.
- **Mitigation:** Enforce module boundaries in CI via `NetArchTest` and offload read-heavy search and analytics to derived projections (ADR-004).
