-- ADR-007: Expand-only actor provenance & causal lineage on automation_execution_log.

ALTER TABLE automation_execution_log
    ADD COLUMN IF NOT EXISTS actor_type     TEXT NOT NULL DEFAULT 'AUTOMATION',
    ADD COLUMN IF NOT EXISTS actor_id       UUID NULL,
    ADD COLUMN IF NOT EXISTS correlation_id TEXT NULL,
    ADD COLUMN IF NOT EXISTS causation_id   TEXT NULL;

CREATE INDEX IF NOT EXISTS idx_automation_log_tenant_correlation
    ON automation_execution_log (tenant_id, correlation_id)
    WHERE correlation_id IS NOT NULL;
