-- Orders (OMS): Multi-channel orders, raw external lines, and resolved leaf-SKU fulfillment lines

CREATE TYPE order_status AS ENUM (
    'NEW', 'UNMAPPED', 'BACKORDERED', 'RESERVED', 'PACKED', 'SHIPPED', 'CANCELLED'
);

CREATE TABLE orders (
    order_id          UUID         NOT NULL,
    tenant_id         UUID         NOT NULL,
    channel_id        TEXT         NOT NULL,
    external_order_id TEXT         NOT NULL,
    warehouse_id      UUID         NOT NULL,
    status            order_status NOT NULL DEFAULT 'NEW',
    status_reason     TEXT,
    carrier_code      TEXT,
    tracking_number   TEXT,
    created_at        TIMESTAMPTZ  NOT NULL DEFAULT now(),
    updated_at        TIMESTAMPTZ  NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, order_id),
    CONSTRAINT uq_orders_external UNIQUE (tenant_id, channel_id, external_order_id)
);

CREATE INDEX idx_orders_status_created
    ON orders (tenant_id, status, created_at DESC);

CREATE TABLE order_lines (
    line_id      UUID           NOT NULL,
    tenant_id    UUID           NOT NULL,
    order_id     UUID           NOT NULL,
    external_sku TEXT           NOT NULL,
    quantity     BIGINT         NOT NULL CHECK (quantity > 0),
    unit_price   NUMERIC(18, 4) NOT NULL DEFAULT 0 CHECK (unit_price >= 0),
    currency     CHAR(3)        NOT NULL DEFAULT 'USD',
    PRIMARY KEY (tenant_id, line_id),
    CONSTRAINT fk_order_lines_order FOREIGN KEY (tenant_id, order_id)
        REFERENCES orders (tenant_id, order_id) ON DELETE CASCADE
);

CREATE TABLE order_resolved_lines (
    tenant_id  UUID   NOT NULL,
    order_id   UUID   NOT NULL,
    sku_id     UUID   NOT NULL,
    quantity   BIGINT NOT NULL CHECK (quantity > 0),
    picked_qty BIGINT NOT NULL DEFAULT 0 CHECK (picked_qty >= 0 AND picked_qty <= quantity),
    PRIMARY KEY (tenant_id, order_id, sku_id),
    CONSTRAINT fk_order_resolved_order FOREIGN KEY (tenant_id, order_id)
        REFERENCES orders (tenant_id, order_id) ON DELETE CASCADE
);
