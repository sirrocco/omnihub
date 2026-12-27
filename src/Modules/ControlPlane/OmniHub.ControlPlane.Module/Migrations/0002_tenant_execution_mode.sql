-- Expand-and-contract migration (DDIA Ch. 4): add fail-closed execution_mode to control_plane.tenants

ALTER TABLE control_plane.tenants
    ADD COLUMN execution_mode TEXT NOT NULL DEFAULT 'SHADOW'
    CONSTRAINT chk_tenants_execution_mode CHECK (execution_mode IN ('SHADOW', 'LIVE'));
