ALTER TABLE policies
    ADD COLUMN file_shadow_copy_enabled boolean NOT NULL DEFAULT false,
    ADD COLUMN print_shadow_enabled boolean NOT NULL DEFAULT false,
    ADD COLUMN shadow_max_bytes integer NOT NULL DEFAULT 1048576
        CHECK (shadow_max_bytes BETWEEN 1024 AND 8388608);

CREATE TABLE shadow_copies (
    id uuid PRIMARY KEY,
    device_id uuid NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
    event_id uuid NOT NULL REFERENCES events(id) ON DELETE CASCADE,
    category text NOT NULL CHECK (category IN ('file','print')),
    filename text NOT NULL,
    media_type text NOT NULL,
    size integer NOT NULL CHECK (size > 0),
    sha256 text NOT NULL CHECK (sha256 ~ '^[0-9a-f]{64}$'),
    content_protected bytea NOT NULL,
    truncated boolean NOT NULL DEFAULT false,
    created_at timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX shadow_copies_device ON shadow_copies(device_id, created_at DESC);
CREATE INDEX shadow_copies_event ON shadow_copies(event_id);
