-- Expand orders table with human-facing order number, customer/shipping details,
-- payment/COD metadata, and original channel placement timestamp (additive, zero-downtime).

ALTER TABLE orders
    ADD COLUMN IF NOT EXISTS external_order_number TEXT,
    ADD COLUMN IF NOT EXISTS placed_at             TIMESTAMPTZ,
    ADD COLUMN IF NOT EXISTS customer_name         TEXT,
    ADD COLUMN IF NOT EXISTS customer_email        TEXT,
    ADD COLUMN IF NOT EXISTS customer_phone        TEXT,
    ADD COLUMN IF NOT EXISTS shipping_address_json JSONB,
    ADD COLUMN IF NOT EXISTS total_amount          NUMERIC(18, 4) NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS currency              CHAR(3)        NOT NULL DEFAULT 'USD',
    ADD COLUMN IF NOT EXISTS financial_status      TEXT,
    ADD COLUMN IF NOT EXISTS payment_method        TEXT,
    ADD COLUMN IF NOT EXISTS is_cash_on_delivery   BOOLEAN        NOT NULL DEFAULT FALSE,
    ADD COLUMN IF NOT EXISTS customer_note         TEXT;
