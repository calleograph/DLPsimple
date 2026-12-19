CREATE TABLE event_shards (
    month text PRIMARY KEY CHECK (month ~ '^[0-9]{4}-(0[1-9]|1[0-2])$'),
    table_name text UNIQUE NOT NULL CHECK (table_name ~ '^event_shard_[0-9]{6}$'),
    rows bigint NOT NULL CHECK (rows >= 0),
    size_bytes bigint NOT NULL CHECK (size_bytes >= 0),
    raw_rows bigint NOT NULL DEFAULT 0 CHECK (raw_rows >= 0),
    raw_bytes bigint NOT NULL DEFAULT 0 CHECK (raw_bytes >= 0),
    created_at timestamptz NOT NULL DEFAULT now(),
    created_by text NOT NULL
);
