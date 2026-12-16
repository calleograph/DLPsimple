ALTER TABLE settings ADD COLUMN ai_retention_days integer NOT NULL DEFAULT 30
    CHECK (ai_retention_days BETWEEN 1 AND 3650);

ALTER TABLE policies ADD COLUMN ai_control jsonb NOT NULL DEFAULT '{}'::jsonb;

CREATE TABLE ai_client_inventory (
    device_id uuid PRIMARY KEY REFERENCES devices(id) ON DELETE CASCADE,
    snapshot_id uuid NOT NULL,
    collected_at timestamptz NOT NULL,
    received_at timestamptz NOT NULL DEFAULT now(),
    items jsonb NOT NULL CHECK (jsonb_typeof(items)='array' AND jsonb_array_length(items)<=500)
);
CREATE INDEX ai_client_inventory_received ON ai_client_inventory (received_at);
