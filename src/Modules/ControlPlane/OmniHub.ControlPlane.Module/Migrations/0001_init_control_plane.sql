-- Control Plane schema (ADR-005 & ADR-006): isolated from data-plane tables with zero cross-plane FKs

CREATE SCHEMA IF NOT EXISTS control_plane;

CREATE TABLE control_plane.tenants (
    tenant_id  UUID        PRIMARY KEY,
    slug       TEXT        NOT NULL UNIQUE,
    name       TEXT        NOT NULL,
    cell_id    TEXT        NOT NULL DEFAULT 'shared-1',
    created_at TIMESTAMPTZ NOT NULL DEFAULT now()
);

CREATE TABLE control_plane.users (
    user_id       UUID        PRIMARY KEY,
    tenant_id     UUID        NOT NULL REFERENCES control_plane.tenants (tenant_id) ON DELETE CASCADE,
    email         TEXT        NOT NULL,
    role          TEXT        NOT NULL,
    password_hash TEXT        NOT NULL,
    created_at    TIMESTAMPTZ NOT NULL DEFAULT now(),
    CONSTRAINT uq_control_plane_users_email UNIQUE (tenant_id, email)
);
