-- Idempotent pick-commit ledger inside Orders so a crash between InventoryLedger.CommitPickAsync
-- and Orders.picked_qty update self-heals cleanly on scanner retry (DDIA Ch. 7).

CREATE TABLE IF NOT EXISTS order_pick_commits (
    tenant_id       UUID        NOT NULL,
    idempotency_key TEXT        NOT NULL,
    order_id        UUID        NOT NULL,
    sku_id          UUID        NOT NULL,
    quantity        BIGINT      NOT NULL CHECK (quantity > 0),
    committed_at    TIMESTAMPTZ NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, idempotency_key),
    CONSTRAINT fk_order_pick_commits_order FOREIGN KEY (tenant_id, order_id)
        REFERENCES orders (tenant_id, order_id) ON DELETE CASCADE
);
