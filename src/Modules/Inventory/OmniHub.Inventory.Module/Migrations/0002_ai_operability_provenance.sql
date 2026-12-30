-- ADR-007: Expand-only AI-operability actor provenance & causal lineage on append-only Inventory & Outbox tables.

ALTER TABLE inventory_ledger
    ADD COLUMN IF NOT EXISTS actor_type          TEXT NOT NULL DEFAULT 'SYSTEM',
    ADD COLUMN IF NOT EXISTS actor_id            UUID NULL,
    ADD COLUMN IF NOT EXISTS on_behalf_of_user_id UUID NULL,
    ADD COLUMN IF NOT EXISTS correlation_id      TEXT NULL,
    ADD COLUMN IF NOT EXISTS reason_ref          TEXT NULL;

CREATE INDEX IF NOT EXISTS idx_ledger_tenant_reference
    ON inventory_ledger (tenant_id, reference_id, created_at DESC);

CREATE INDEX IF NOT EXISTS idx_ledger_tenant_correlation
    ON inventory_ledger (tenant_id, correlation_id)
    WHERE correlation_id IS NOT NULL;

ALTER TABLE outbox_events
    ADD COLUMN IF NOT EXISTS actor_type     TEXT NOT NULL DEFAULT 'SYSTEM',
    ADD COLUMN IF NOT EXISTS actor_id       UUID NULL,
    ADD COLUMN IF NOT EXISTS correlation_id TEXT NULL,
    ADD COLUMN IF NOT EXISTS causation_id   TEXT NULL;

CREATE INDEX IF NOT EXISTS idx_outbox_tenant_correlation
    ON outbox_events (tenant_id, correlation_id)
    WHERE correlation_id IS NOT NULL;
