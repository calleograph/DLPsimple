CREATE TABLE browser_bindings (
    source_id uuid PRIMARY KEY REFERENCES devices(id),
    device_id uuid NOT NULL REFERENCES devices(id),
    configured_account text CHECK (length(configured_account) BETWEEN 1 AND 160),
    bound_at timestamptz NOT NULL,
    CHECK (source_id <> device_id)
);

ALTER TABLE events ADD COLUMN subject_device_id uuid REFERENCES devices(id),
    ADD COLUMN configured_account text CHECK (length(configured_account) BETWEEN 1 AND 160),
    ADD CHECK (configured_account IS NULL OR subject_device_id IS NOT NULL);
CREATE INDEX events_subject_device_time ON events (subject_device_id, occurred_at DESC, id) WHERE subject_device_id IS NOT NULL;
CREATE INDEX events_configured_account_time ON events (lower(configured_account) text_pattern_ops, occurred_at DESC, id)
    WHERE configured_account IS NOT NULL;
