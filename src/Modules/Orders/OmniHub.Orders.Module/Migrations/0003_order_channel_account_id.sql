-- Additive multi-account isolation for Orders (ADR-005):
-- Scope external order uniqueness by (tenant_id, channel_id, channel_account_id, external_order_id)
-- so a tenant connecting multiple stores on the same channel (e.g. 2 Shopify stores) never collides.

ALTER TABLE orders
    ADD COLUMN IF NOT EXISTS channel_account_id TEXT NOT NULL DEFAULT 'default';

ALTER TABLE orders
    DROP CONSTRAINT IF EXISTS uq_orders_external;

ALTER TABLE orders
    ADD CONSTRAINT uq_orders_external UNIQUE (tenant_id, channel_id, channel_account_id, external_order_id);
