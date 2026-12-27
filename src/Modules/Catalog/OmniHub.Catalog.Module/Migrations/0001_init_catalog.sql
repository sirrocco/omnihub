-- Catalog (PIM): SKUs, 1-level Bundles, and Multi-Channel Listing Mappings

CREATE TABLE catalog_skus (
    sku_id      UUID        NOT NULL,
    tenant_id   UUID        NOT NULL,
    sku_code    TEXT        NOT NULL,
    name        TEXT        NOT NULL,
    barcode     TEXT,
    is_bundle   BOOLEAN     NOT NULL DEFAULT FALSE,
    created_at  TIMESTAMPTZ NOT NULL DEFAULT now(),
    updated_at  TIMESTAMPTZ NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, sku_id),
    CONSTRAINT uq_catalog_skus_code UNIQUE (tenant_id, sku_code)
);

CREATE INDEX idx_catalog_skus_barcode
    ON catalog_skus (tenant_id, barcode)
    WHERE barcode IS NOT NULL;

CREATE TABLE catalog_bundle_components (
    tenant_id        UUID   NOT NULL,
    bundle_sku_id    UUID   NOT NULL,
    component_sku_id UUID   NOT NULL,
    quantity         BIGINT NOT NULL CHECK (quantity > 0),
    PRIMARY KEY (tenant_id, bundle_sku_id, component_sku_id),
    CONSTRAINT chk_bundle_not_self CHECK (bundle_sku_id <> component_sku_id),
    CONSTRAINT fk_bundle_parent FOREIGN KEY (tenant_id, bundle_sku_id)
        REFERENCES catalog_skus (tenant_id, sku_id) ON DELETE CASCADE,
    CONSTRAINT fk_bundle_component FOREIGN KEY (tenant_id, component_sku_id)
        REFERENCES catalog_skus (tenant_id, sku_id) ON DELETE RESTRICT
);

CREATE TABLE catalog_channel_listings (
    listing_id          UUID           NOT NULL,
    tenant_id           UUID           NOT NULL,
    channel_id          TEXT           NOT NULL,
    external_listing_id TEXT           NOT NULL,
    external_sku        TEXT           NOT NULL,
    sku_id              UUID           NOT NULL,
    pack_multiplier     BIGINT         NOT NULL DEFAULT 1 CHECK (pack_multiplier > 0),
    price               NUMERIC(18, 4) NOT NULL DEFAULT 0 CHECK (price >= 0),
    currency            CHAR(3)        NOT NULL DEFAULT 'USD',
    active              BOOLEAN        NOT NULL DEFAULT TRUE,
    created_at          TIMESTAMPTZ    NOT NULL DEFAULT now(),
    updated_at          TIMESTAMPTZ    NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, listing_id),
    CONSTRAINT uq_channel_external_sku UNIQUE (tenant_id, channel_id, external_sku),
    CONSTRAINT uq_channel_external_listing UNIQUE (tenant_id, channel_id, external_listing_id),
    CONSTRAINT fk_channel_listing_sku FOREIGN KEY (tenant_id, sku_id)
        REFERENCES catalog_skus (tenant_id, sku_id) ON DELETE RESTRICT
);

CREATE INDEX idx_channel_listings_sku
    ON catalog_channel_listings (tenant_id, sku_id)
    WHERE active = TRUE;
