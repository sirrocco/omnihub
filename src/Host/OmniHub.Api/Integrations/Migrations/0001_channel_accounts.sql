-- Per-tenant sales channel & courier account configurations (cell-ready data-plane table).
-- Non-sensitive settings live in settings_json; all Secret fields are encrypted at rest in encrypted_secrets.

CREATE TABLE channel_accounts (
    tenant_id         UUID        NOT NULL,
    channel_id        TEXT        NOT NULL,
    account_id        TEXT        NOT NULL,
    display_name      TEXT        NOT NULL,
    base_url          TEXT        NOT NULL,
    settings_json     JSONB       NOT NULL DEFAULT '{}'::jsonb,
    encrypted_secrets TEXT        NOT NULL DEFAULT '',
    secret_keys       TEXT[]      NOT NULL DEFAULT '{}'::text[],
    enabled           BOOLEAN     NOT NULL DEFAULT TRUE,
    created_at        TIMESTAMPTZ NOT NULL DEFAULT now(),
    updated_at        TIMESTAMPTZ NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, channel_id, account_id)
);

CREATE INDEX idx_channel_accounts_tenant_channel
    ON channel_accounts (tenant_id, channel_id)
    WHERE enabled = TRUE;
