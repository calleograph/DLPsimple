CREATE TABLE software_inventory (
    device_id uuid PRIMARY KEY REFERENCES devices(id) ON DELETE CASCADE,
    snapshot_id uuid NOT NULL,
    collected_at timestamptz NOT NULL,
    received_at timestamptz NOT NULL DEFAULT now(),
    items jsonb NOT NULL CHECK (jsonb_typeof(items)='array' AND jsonb_array_length(items)<=1000)
);
