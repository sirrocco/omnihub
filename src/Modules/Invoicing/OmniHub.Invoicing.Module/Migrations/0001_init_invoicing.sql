-- Invoicing (ADR-005): Per-Tenant Gap-Free Sequential Counters & VAT Invoices

CREATE TABLE invoicing_counters (
    tenant_id   UUID   NOT NULL,
    series      TEXT   NOT NULL,
    fiscal_year INT    NOT NULL,
    last_number BIGINT NOT NULL DEFAULT 0 CHECK (last_number >= 0),
    PRIMARY KEY (tenant_id, series, fiscal_year)
);

CREATE TABLE invoicing_invoices (
    invoice_id      UUID           NOT NULL,
    tenant_id       UUID           NOT NULL,
    order_id        UUID           NOT NULL,
    series          TEXT           NOT NULL,
    fiscal_year     INT            NOT NULL,
    sequence_number BIGINT         NOT NULL CHECK (sequence_number > 0),
    invoice_number  TEXT           NOT NULL,
    net_total       NUMERIC(18, 4) NOT NULL CHECK (net_total >= 0),
    vat_rate        NUMERIC(5, 4)  NOT NULL CHECK (vat_rate >= 0 AND vat_rate <= 1),
    vat_total       NUMERIC(18, 4) NOT NULL CHECK (vat_total >= 0),
    gross_total     NUMERIC(18, 4) NOT NULL CHECK (gross_total >= 0),
    currency        CHAR(3)        NOT NULL,
    idempotency_key TEXT           NOT NULL,
    issued_at       TIMESTAMPTZ    NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, invoice_id),
    CONSTRAINT uq_invoice_sequence UNIQUE (tenant_id, series, fiscal_year, sequence_number),
    CONSTRAINT uq_invoice_idempotency UNIQUE (tenant_id, idempotency_key)
);

CREATE INDEX idx_invoicing_order
    ON invoicing_invoices (tenant_id, order_id);
