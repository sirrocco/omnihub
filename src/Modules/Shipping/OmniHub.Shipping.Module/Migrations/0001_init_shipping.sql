-- OmniHub Shipping Module — Cell-Ready Schema (ADR-003 & ADR-005)
-- Every table carries a direct tenant_id UUID NOT NULL and UUIDv7 primary keys.

CREATE TABLE IF NOT EXISTS shipments (
    shipment_id              UUID           PRIMARY KEY,
    tenant_id                UUID           NOT NULL,
    order_id                 UUID           NOT NULL,
    carrier_code             TEXT           NOT NULL,
    channel_account_id       TEXT           NOT NULL,
    service_code             TEXT           NOT NULL DEFAULT 'STANDARD',
    status                   TEXT           NOT NULL DEFAULT 'PENDING',
    idempotency_key          TEXT           NOT NULL,
    tracking_number          TEXT           NULL,
    carrier_ref              TEXT           NULL,
    label_format             TEXT           NOT NULL DEFAULT 'PDF',
    label_paper_size         TEXT           NOT NULL DEFAULT 'A6',
    label_storage_key        TEXT           NULL,
    weight_kg                NUMERIC(10,3)  NOT NULL DEFAULT 1.000 CHECK (weight_kg > 0),
    cod_amount               NUMERIC(14,2)  NOT NULL DEFAULT 0.00 CHECK (cod_amount >= 0),
    currency                 TEXT           NOT NULL DEFAULT 'RON',
    pickup_point_id          TEXT           NULL,
    recipient_name           TEXT           NOT NULL,
    recipient_street         TEXT           NOT NULL,
    recipient_city           TEXT           NOT NULL,
    recipient_county         TEXT           NULL,
    recipient_postal_code    TEXT           NOT NULL,
    recipient_country        TEXT           NOT NULL DEFAULT 'RO',
    recipient_phone          TEXT           NULL,
    recipient_email          TEXT           NULL,
    channel_id               TEXT           NULL,
    external_order_id        TEXT           NULL,
    order_channel_account_id TEXT           NULL,
    channel_notified_at      TIMESTAMPTZ    NULL,
    notes                    TEXT           NULL,
    sender_override_json     JSONB          NULL,
    safe_error_message       TEXT           NULL,
    attempt_count            INT            NOT NULL DEFAULT 0,
    next_attempt_at          TIMESTAMPTZ    NOT NULL DEFAULT NOW(),
    created_at               TIMESTAMPTZ    NOT NULL DEFAULT NOW(),
    updated_at               TIMESTAMPTZ    NOT NULL DEFAULT NOW(),
    UNIQUE (tenant_id, idempotency_key)
);

CREATE INDEX IF NOT EXISTS ix_shipments_tenant_order
    ON shipments (tenant_id, order_id, created_at DESC);

CREATE INDEX IF NOT EXISTS ix_shipments_worker_poll
    ON shipments (status, next_attempt_at)
    WHERE status IN ('PENDING', 'RETRY_SCHEDULED', 'RECONCILING', 'CANCEL_PENDING');

CREATE TABLE IF NOT EXISTS shipment_parcels (
    parcel_id        UUID           PRIMARY KEY,
    tenant_id        UUID           NOT NULL,
    shipment_id      UUID           NOT NULL REFERENCES shipments(shipment_id) ON DELETE CASCADE,
    sequence_number  INT            NOT NULL,
    weight_kg        NUMERIC(10,3)  NOT NULL CHECK (weight_kg > 0),
    length_cm        NUMERIC(8,2)   NULL,
    width_cm         NUMERIC(8,2)   NULL,
    height_cm        NUMERIC(8,2)   NULL,
    contents         TEXT           NULL,
    created_at       TIMESTAMPTZ    NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS ix_shipment_parcels_tenant_shipment
    ON shipment_parcels (tenant_id, shipment_id, sequence_number);
