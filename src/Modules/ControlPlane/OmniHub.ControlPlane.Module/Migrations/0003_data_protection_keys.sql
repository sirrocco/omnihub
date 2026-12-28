-- Cluster-wide ASP.NET Core DataProtection key ring stored in control_plane so
-- Api, EdgeProxy, and ConnectorWorker share encrypted credential/cookie keys across restarts.

CREATE TABLE IF NOT EXISTS control_plane.data_protection_keys (
    key_id        UUID        PRIMARY KEY,
    friendly_name TEXT        NOT NULL,
    xml           TEXT        NOT NULL,
    created_at    TIMESTAMPTZ NOT NULL DEFAULT now()
);
