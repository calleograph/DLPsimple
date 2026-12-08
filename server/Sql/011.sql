CREATE TABLE hardware_inventory (
    device_id uuid PRIMARY KEY REFERENCES devices(id) ON DELETE CASCADE,
    snapshot_id uuid NOT NULL,
    collected_at timestamptz NOT NULL,
    received_at timestamptz NOT NULL DEFAULT now(),
    architecture text NOT NULL CHECK (architecture IN ('x86','x64','arm','arm64')),
    logical_cpu_count integer NOT NULL CHECK (logical_cpu_count BETWEEN 1 AND 65535),
    memory_bytes bigint NOT NULL CHECK (memory_bytes BETWEEN 1048576 AND 9007199254740991 AND memory_bytes % 1024 = 0)
);
