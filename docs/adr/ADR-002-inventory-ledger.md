# ADR-002: Append-Only Inventory Ledger & Transactional Outbox

**Status:** Accepted  
**Scope:** Inventory Data Model, Concurrency Control, Event Publishing, FIFO/FEFO Valuation  
**Principles:** DDIA (Preventing Lost Updates, System of Record) · APOSD (Deep Modules, Define Errors Out of Existence)

## Context
Updating a mutable `products.quantity` integer directly causes three classic production failures at scale:
1. **Lost updates** when two channels sell the last unit concurrently.
2. **Deadlocks** when overlapping multi-SKU orders lock rows in opposite orders.
3. **Missing auditability** for FIFO/FEFO batch valuation and shrinkage investigations.

Furthermore, writing to PostgreSQL and publishing to a message broker in two separate steps creates dual-write drift when the process crashes between them.

## Decision
Model all physical and logical stock changes as an **append-only `inventory_ledger` table** paired with a materialized `inventory_balances` table updated inside the same ACID transaction. Wrap all write paths behind a single deep module—`IInventoryLedger`—that owns lock ordering, idempotency, FIFO/FEFO batch consumption, and writing domain events to `outbox_events` in the same commit.

Default to **application code (C# + `Npgsql` via `ITenantDbRouter` + Dapper set-based SQL CTEs)** inside explicit `READ COMMITTED` transactions rather than PL/pgSQL stored procedures, preserving single-language tooling and rolling upgrades. Keep structural invariants (`CHECK` constraints, unique idempotency keys, immutability trigger) inside PostgreSQL.

### Deep Public Interface (`OmniHub.Inventory.Contracts`)
```csharp
public interface IInventoryLedger
{
    Task<ReservationResult> ReserveAsync(ReserveInventoryCommand cmd, CancellationToken ct = default);
    Task<ReleaseResult> ReleaseAsync(ReleaseReservationCommand cmd, CancellationToken ct = default); // Idempotent no-op if already released
    Task<PickCommitResult> CommitPickAsync(CommitPickCommand cmd, CancellationToken ct = default);
    Task ReceiveAsync(ReceiveInventoryCommand cmd, CancellationToken ct = default);
    Task AdjustAsync(AdjustInventoryCommand cmd, CancellationToken ct = default);
}
```

### Mandatory Global Lock Hierarchy (Deadlock Prevention)
Every transactional write must acquire locks in this exact order:
1. **`idempotency_keys`** — `INSERT ... ON CONFLICT DO NOTHING` (serializes duplicate retries).
2. **`inventory_balances`** — `SELECT ... FOR UPDATE` sorted deterministically by **`(warehouse_id ASC, sku_id ASC)`** after expanding bundles to leaf SKUs.
3. **`inventory_reservations`** — Always locked after parent balance row.
4. **`inventory_cost_layers`** — Ordered by `(received_at ASC, layer_id ASC)` for FIFO or `(expiry_date ASC NULLS LAST, received_at ASC, layer_id ASC)` for FEFO.

### Canonical PostgreSQL 16+ Reference DDL
```sql
CREATE TYPE inventory_movement_type AS ENUM (
    'RECEIVE', 'RESERVE', 'RELEASE', 'PICK_COMMIT', 'ADJUST', 'RETURN'
);

CREATE TYPE reservation_status AS ENUM ('ACTIVE', 'FULFILLED', 'RELEASED');

CREATE TABLE idempotency_keys (
    tenant_id        UUID        NOT NULL,
    operation_type   TEXT        NOT NULL,
    idempotency_key  TEXT        NOT NULL,
    response_payload JSONB       NOT NULL DEFAULT '{}'::jsonb,
    created_at       TIMESTAMPTZ NOT NULL DEFAULT now(),
    expires_at       TIMESTAMPTZ NOT NULL DEFAULT now() + INTERVAL '30 days',
    PRIMARY KEY (tenant_id, operation_type, idempotency_key)
);

CREATE INDEX idx_idempotency_keys_expires ON idempotency_keys (expires_at);

CREATE TABLE inventory_balances (
    tenant_id     UUID        NOT NULL,
    warehouse_id  UUID        NOT NULL,
    sku_id        UUID        NOT NULL,
    on_hand_qty   BIGINT      NOT NULL DEFAULT 0,
    reserved_qty  BIGINT      NOT NULL DEFAULT 0,
    available_qty BIGINT      GENERATED ALWAYS AS (on_hand_qty - reserved_qty) STORED,
    version       BIGINT      NOT NULL DEFAULT 0,
    updated_at    TIMESTAMPTZ NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, warehouse_id, sku_id),
    CONSTRAINT chk_balances_non_negative CHECK (
        on_hand_qty >= 0 AND reserved_qty >= 0 AND on_hand_qty >= reserved_qty
    )
);

CREATE TABLE inventory_reservations (
    tenant_id     UUID               NOT NULL,
    order_id      UUID               NOT NULL,
    warehouse_id  UUID               NOT NULL,
    sku_id        UUID               NOT NULL,
    reserved_qty  BIGINT             NOT NULL CHECK (reserved_qty > 0),
    fulfilled_qty BIGINT             NOT NULL DEFAULT 0 CHECK (fulfilled_qty >= 0),
    status        reservation_status NOT NULL DEFAULT 'ACTIVE',
    created_at    TIMESTAMPTZ        NOT NULL DEFAULT now(),
    updated_at    TIMESTAMPTZ        NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, order_id, warehouse_id, sku_id),
    CONSTRAINT chk_fulfilled_lte_reserved CHECK (fulfilled_qty <= reserved_qty)
);

CREATE INDEX idx_reservations_active_sku
    ON inventory_reservations (tenant_id, warehouse_id, sku_id)
    WHERE status = 'ACTIVE';

CREATE TABLE inventory_cost_layers (
    layer_id      UUID           PRIMARY KEY,
    tenant_id     UUID           NOT NULL,
    warehouse_id  UUID           NOT NULL,
    bin_id        UUID           NOT NULL,
    sku_id        UUID           NOT NULL,
    batch_number  TEXT,
    expiry_date   DATE,
    received_at   TIMESTAMPTZ    NOT NULL DEFAULT now(),
    initial_qty   BIGINT         NOT NULL CHECK (initial_qty > 0),
    remaining_qty BIGINT         NOT NULL CHECK (remaining_qty >= 0 AND remaining_qty <= initial_qty),
    unit_cost     NUMERIC(18, 4) NOT NULL CHECK (unit_cost >= 0),
    currency      CHAR(3)        NOT NULL,
    po_id         UUID,
    created_at    TIMESTAMPTZ    NOT NULL DEFAULT now()
);

CREATE INDEX idx_cost_layers_fifo_active
    ON inventory_cost_layers (tenant_id, warehouse_id, bin_id, sku_id, received_at ASC, layer_id ASC)
    WHERE remaining_qty > 0;

CREATE INDEX idx_cost_layers_fefo_active
    ON inventory_cost_layers (tenant_id, warehouse_id, bin_id, sku_id, expiry_date ASC NULLS LAST, received_at ASC, layer_id ASC)
    WHERE remaining_qty > 0;

CREATE TABLE inventory_ledger (
    ledger_id       UUID                    NOT NULL,
    tenant_id       UUID                    NOT NULL,
    warehouse_id    UUID                    NOT NULL,
    bin_id          UUID,
    sku_id          UUID                    NOT NULL,
    layer_id        UUID,
    movement_type   inventory_movement_type NOT NULL,
    on_hand_delta   BIGINT                  NOT NULL DEFAULT 0,
    reserved_delta  BIGINT                  NOT NULL DEFAULT 0,
    unit_cost       NUMERIC(18, 4),
    currency        CHAR(3),
    reference_type  TEXT                    NOT NULL,
    reference_id    UUID                    NOT NULL,
    idempotency_key TEXT                    NOT NULL,
    created_at      TIMESTAMPTZ             NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, created_at, ledger_id),
    CONSTRAINT chk_ledger_nonzero_delta CHECK (on_hand_delta <> 0 OR reserved_delta <> 0)
) PARTITION BY RANGE (created_at);

CREATE INDEX idx_ledger_sku_history
    ON inventory_ledger (tenant_id, warehouse_id, sku_id, created_at DESC);

CREATE OR REPLACE FUNCTION reject_ledger_mutation()
RETURNS TRIGGER LANGUAGE plpgsql AS $$
BEGIN
    RAISE EXCEPTION 'inventory_ledger is append-only; % is forbidden', TG_OP;
END;
$$;

CREATE TRIGGER trg_inventory_ledger_immutable
    BEFORE UPDATE OR DELETE ON inventory_ledger
    FOR EACH ROW EXECUTE FUNCTION reject_ledger_mutation();

CREATE TABLE outbox_events (
    seq_id         BIGINT      GENERATED ALWAYS AS IDENTITY,
    event_id       UUID        NOT NULL,
    tenant_id      UUID        NOT NULL,
    aggregate_type TEXT        NOT NULL,
    aggregate_id   UUID        NOT NULL,
    event_type     TEXT        NOT NULL,
    schema_version INT         NOT NULL DEFAULT 1,
    coalesce_key   TEXT,
    payload        JSONB       NOT NULL,
    created_at     TIMESTAMPTZ NOT NULL DEFAULT now(),
    published_at   TIMESTAMPTZ,
    PRIMARY KEY (seq_id)
);

CREATE INDEX idx_outbox_unpublished
    ON outbox_events (seq_id ASC)
    WHERE published_at IS NULL;
```

## Theoretical Grounding
- **DDIA — Preventing Lost Updates & System of Record (Ch. 7, 11–12):** Explicit row locking eliminates read-modify-write anomalies; deterministic lock ordering eliminates circular deadlocks; immutable ledger facts guarantee forensic auditability.
- **APOSD — Deep Modules (Ch. 4) & Define Errors Out of Existence (Ch. 10):** Five narrow methods hide locking, bundle explosion, FIFO cost layers, and outbox atomicity. Making `ReleaseAsync()` and duplicate scanner `CommitPickAsync()` retries clean no-ops removes exception branching across OMS/WMS callers.

## Consequences & Mitigations
- **Positive:** Prevents overselling mathematically; guarantees at-least-once event publishing without distributed 2PC; verifiable zero drift via periodic ledger sum reconciliation on a read replica.
- **Trade-off:** Hot SKUs contend on their `inventory_balances` row; `inventory_ledger` grows continuously.
- **Mitigation:** Never execute external HTTP calls inside ledger transactions (keep lock holds < 5 ms via set-based CTEs); partition `inventory_ledger` monthly; reserve PL/pgSQL solely if profiling proves network RTT bottlenecks on flash-sale SKUs.
