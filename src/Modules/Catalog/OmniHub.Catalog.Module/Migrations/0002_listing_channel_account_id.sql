-- Additive multi-account isolation for Catalog channel listings:
-- Scope external SKU and listing ID uniqueness by (tenant_id, channel_id, channel_account_id, ...)
-- so multiple stores on the same channel under one tenant never overwrite each other.

ALTER TABLE catalog_channel_listings
    ADD COLUMN IF NOT EXISTS channel_account_id TEXT NOT NULL DEFAULT 'default';

ALTER TABLE catalog_channel_listings
    DROP CONSTRAINT IF EXISTS uq_channel_external_sku;

ALTER TABLE catalog_channel_listings
    DROP CONSTRAINT IF EXISTS uq_channel_external_listing;

ALTER TABLE catalog_channel_listings
    ADD CONSTRAINT uq_channel_external_sku UNIQUE (tenant_id, channel_id, channel_account_id, external_sku);

ALTER TABLE catalog_channel_listings
    ADD CONSTRAINT uq_channel_external_listing UNIQUE (tenant_id, channel_id, channel_account_id, external_listing_id);
