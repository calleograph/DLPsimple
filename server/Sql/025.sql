CREATE TABLE screenshots (
    id uuid PRIMARY KEY REFERENCES events(id) ON DELETE CASCADE,
    device_id uuid NOT NULL REFERENCES devices(id),
    account text NOT NULL,
    sha256 text NOT NULL CHECK (sha256 ~ '^[0-9a-f]{64}$'),
    size integer NOT NULL CHECK (size > 0),
    width integer NOT NULL CHECK (width > 0),
    height integer NOT NULL CHECK (height > 0),
    content_protected bytea NOT NULL
);

CREATE INDEX screenshots_device_time ON screenshots(device_id, id);
