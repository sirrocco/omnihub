-- Control Plane Identity, Multi-Tenant Memberships, Server-Backed Sessions & Security Audit Log
-- Safely migrates any rows from 0001_init_control_plane.sql's tenant-scoped control_plane.users table.

-- 1. Create global tenant_memberships table
CREATE TABLE IF NOT EXISTS control_plane.tenant_memberships (
    tenant_id         UUID        NOT NULL REFERENCES control_plane.tenants (tenant_id) ON DELETE CASCADE,
    user_id           UUID        NOT NULL,
    role              TEXT        NOT NULL,
    extra_permissions TEXT[]      NOT NULL DEFAULT '{}',
    disabled_at       TIMESTAMPTZ NULL,
    created_at        TIMESTAMPTZ NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, user_id)
);

-- 2. Evolve control_plane.users to global identity (one email/password across workspaces)
ALTER TABLE control_plane.users
    ADD COLUMN IF NOT EXISTS display_name          TEXT        NOT NULL DEFAULT '',
    ADD COLUMN IF NOT EXISTS is_platform_admin     BOOLEAN     NOT NULL DEFAULT FALSE,
    ADD COLUMN IF NOT EXISTS must_change_password  BOOLEAN     NOT NULL DEFAULT FALSE,
    ADD COLUMN IF NOT EXISTS failed_login_attempts INT         NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS locked_until          TIMESTAMPTZ NULL,
    ADD COLUMN IF NOT EXISTS disabled_at           TIMESTAMPTZ NULL;

-- Backfill any pre-existing tenant-scoped users into tenant_memberships before dropping old columns
DO $$
BEGIN
    IF EXISTS (
        SELECT 1 FROM information_schema.columns
        WHERE table_schema = 'control_plane' AND table_name = 'users' AND column_name = 'tenant_id'
    ) THEN
        INSERT INTO control_plane.tenant_memberships (tenant_id, user_id, role, created_at)
        SELECT tenant_id, user_id, role, created_at
        FROM control_plane.users
        ON CONFLICT (tenant_id, user_id) DO NOTHING;

        ALTER TABLE control_plane.users DROP CONSTRAINT IF EXISTS uq_control_plane_users_email;
        ALTER TABLE control_plane.users DROP COLUMN IF EXISTS tenant_id;
        ALTER TABLE control_plane.users DROP COLUMN IF EXISTS role;
    END IF;
END $$;

CREATE UNIQUE INDEX IF NOT EXISTS uq_control_plane_users_email_lower
    ON control_plane.users (lower(email));

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'fk_tenant_memberships_user'
    ) THEN
        ALTER TABLE control_plane.tenant_memberships
            ADD CONSTRAINT fk_tenant_memberships_user
            FOREIGN KEY (user_id) REFERENCES control_plane.users (user_id) ON DELETE CASCADE;
    END IF;
END $$;

CREATE INDEX IF NOT EXISTS ix_control_plane_memberships_user
    ON control_plane.tenant_memberships (user_id);

-- 3. Server-backed sessions (stores SHA-256 hash of opaque random cookie token; partial hot index for active lookups)
CREATE TABLE IF NOT EXISTS control_plane.sessions (
    session_id   UUID        PRIMARY KEY,
    token_hash   TEXT        NOT NULL UNIQUE,
    user_id      UUID        NOT NULL REFERENCES control_plane.users (user_id) ON DELETE CASCADE,
    tenant_id    UUID        NOT NULL REFERENCES control_plane.tenants (tenant_id) ON DELETE CASCADE,
    tenant_slug  TEXT        NOT NULL,
    expires_at   TIMESTAMPTZ NOT NULL,
    last_seen_at TIMESTAMPTZ NOT NULL DEFAULT now(),
    revoked_at   TIMESTAMPTZ NULL,
    created_at   TIMESTAMPTZ NOT NULL DEFAULT now()
);

CREATE INDEX IF NOT EXISTS ix_control_plane_sessions_user_tenant
    ON control_plane.sessions (user_id, tenant_id)
    WHERE revoked_at IS NULL;

CREATE INDEX IF NOT EXISTS ix_control_plane_sessions_expires_at
    ON control_plane.sessions (expires_at);

-- 4. Immutable security audit trail (STRIDE: Repudiation)
CREATE TABLE IF NOT EXISTS control_plane.security_audit_log (
    audit_id      UUID        PRIMARY KEY,
    tenant_id     UUID        NULL,
    actor_user_id UUID        NULL,
    target_user_id UUID       NULL,
    event_type    TEXT        NOT NULL,
    details       TEXT        NOT NULL DEFAULT '',
    created_at    TIMESTAMPTZ NOT NULL DEFAULT now()
);

CREATE INDEX IF NOT EXISTS ix_control_plane_audit_tenant_created
    ON control_plane.security_audit_log (tenant_id, created_at DESC);
