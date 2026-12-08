CREATE TABLE directory_snapshots (
    integration_id uuid PRIMARY KEY REFERENCES integration_settings(id) ON DELETE CASCADE,
    synchronized_at timestamptz NOT NULL,
    state_protected bytea NOT NULL
);
