-- Automation (ADR-004): Custom Order Statuses, IF/THEN Rules, and Partitioned Execution Log

CREATE TABLE automation_custom_statuses (
    tenant_id    UUID        NOT NULL,
    status_code  TEXT        NOT NULL,
    display_name TEXT        NOT NULL,
    color_hex    TEXT        NOT NULL DEFAULT '#2563eb',
    sort_order   INT         NOT NULL DEFAULT 0,
    updated_at   TIMESTAMPTZ NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, status_code)
);

CREATE TABLE automation_rules (
    rule_id              UUID        NOT NULL,
    tenant_id            UUID        NOT NULL,
    name                 TEXT        NOT NULL,
    trigger_event        TEXT        NOT NULL,
    condition_channel_id TEXT,
    action_type          TEXT        NOT NULL,
    action_target        TEXT        NOT NULL,
    enabled              BOOLEAN     NOT NULL DEFAULT TRUE,
    created_at           TIMESTAMPTZ NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, rule_id)
);

CREATE INDEX idx_automation_rules_trigger
    ON automation_rules (tenant_id, trigger_event)
    WHERE enabled = TRUE;

CREATE TABLE automation_execution_log (
    execution_id  UUID        NOT NULL,
    tenant_id     UUID        NOT NULL,
    rule_id       UUID,
    order_id      UUID        NOT NULL,
    trigger_event TEXT        NOT NULL,
    hop_count     INT         NOT NULL CHECK (hop_count >= 0),
    outcome       TEXT        NOT NULL,
    detail        TEXT        NOT NULL,
    executed_at   TIMESTAMPTZ NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, executed_at, execution_id)
) PARTITION BY RANGE (executed_at);

CREATE TABLE automation_execution_log_default PARTITION OF automation_execution_log DEFAULT;

CREATE INDEX idx_automation_log_order
    ON automation_execution_log (tenant_id, order_id, executed_at DESC);
