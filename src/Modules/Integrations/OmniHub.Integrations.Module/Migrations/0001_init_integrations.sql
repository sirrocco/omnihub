-- Per-tenant sales channel & courier account configurations + durable sync jobs (cell-ready data-plane tables).
-- Non-sensitive settings live in settings_json; all Secret fields are encrypted at rest in encrypted_secrets.

CREATE TABLE IF NOT EXISTS channel_accounts (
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

CREATE INDEX IF NOT EXISTS idx_channel_accounts_tenant_channel
    ON channel_accounts (tenant_id, channel_id)
    WHERE enabled = TRUE;

CREATE TABLE IF NOT EXISTS integration_sync_jobs (
    job_id                   UUID        NOT NULL,
    tenant_id                UUID        NOT NULL,
    channel_id               TEXT        NOT NULL,
    account_id               TEXT        NOT NULL,
    job_type                 TEXT        NOT NULL,
    status                   TEXT        NOT NULL DEFAULT 'Pending',
    create_missing_skus      BOOLEAN     NOT NULL DEFAULT FALSE,
    import_initial_stock     BOOLEAN     NOT NULL DEFAULT FALSE,
    retry_unmapped_orders    BOOLEAN     NOT NULL DEFAULT TRUE,
    warehouse_id             UUID        NOT NULL,
    bin_id                   UUID        NOT NULL,
    since_iso                TEXT,
    pages_processed          INT         NOT NULL DEFAULT 0,
    fetched_count            INT         NOT NULL DEFAULT 0,
    linked_count             INT         NOT NULL DEFAULT 0,
    created_skus_count       INT         NOT NULL DEFAULT 0,
    stock_seeded_count       INT         NOT NULL DEFAULT 0,
    unmatched_count          INT         NOT NULL DEFAULT 0,
    retried_orders_count     INT         NOT NULL DEFAULT 0,
    allocated_orders_count   INT         NOT NULL DEFAULT 0,
    error_message            TEXT,
    unmatched_listings_json  JSONB       NOT NULL DEFAULT '[]'::jsonb,
    started_at               TIMESTAMPTZ NOT NULL DEFAULT now(),
    completed_at             TIMESTAMPTZ,
    updated_at               TIMESTAMPTZ NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, job_id),
    CONSTRAINT chk_sync_job_type CHECK (job_type IN ('LISTING_SYNC', 'ORDER_SYNC')),
    CONSTRAINT chk_sync_job_status CHECK (status IN ('Pending', 'Running', 'Completed', 'Failed'))
);

CREATE INDEX IF NOT EXISTS idx_integration_sync_jobs_pending
    ON integration_sync_jobs (started_at ASC)
    WHERE status = 'Pending';
