-- ADR-002: Append-Only Inventory Ledger & Transactional Outbox (PostgreSQL 16+)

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

CREATE TABLE inventory_ledger_default PARTITION OF inventory_ledger DEFAULT;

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
