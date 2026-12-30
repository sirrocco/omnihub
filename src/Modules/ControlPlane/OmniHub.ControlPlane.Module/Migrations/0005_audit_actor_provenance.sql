-- ADR-007: Expand-only dual-identity provenance & correlation on control_plane.security_audit_log.

ALTER TABLE control_plane.security_audit_log
    ADD COLUMN IF NOT EXISTS actor_type           TEXT NOT NULL DEFAULT 'HUMAN',
    ADD COLUMN IF NOT EXISTS on_behalf_of_user_id UUID NULL,
    ADD COLUMN IF NOT EXISTS correlation_id       TEXT NULL;

CREATE INDEX IF NOT EXISTS idx_control_plane_audit_tenant_correlation
    ON control_plane.security_audit_log (tenant_id, correlation_id)
    WHERE correlation_id IS NOT NULL;
