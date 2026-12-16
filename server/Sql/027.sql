ALTER TABLE settings ADD COLUMN screenshot_retention_days integer NOT NULL DEFAULT 14
    CHECK (screenshot_retention_days BETWEEN 1 AND 3650);

ALTER TABLE policies ADD COLUMN screen_interval_seconds integer NOT NULL DEFAULT 300
        CHECK (screen_interval_seconds BETWEEN 30 AND 3600),
    ADD COLUMN screen_event_delay_seconds integer NOT NULL DEFAULT 60
        CHECK (screen_event_delay_seconds BETWEEN 5 AND 3600),
    ADD COLUMN screen_jpeg_quality integer NOT NULL DEFAULT 55
        CHECK (screen_jpeg_quality BETWEEN 40 AND 85),
    ADD COLUMN screen_max_side integer NOT NULL DEFAULT 1280
        CHECK (screen_max_side BETWEEN 800 AND 2560);

CREATE TABLE remote_install_account (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    username text NOT NULL CHECK (char_length(username) BETWEEN 1 AND 120),
    password_protected bytea NOT NULL,
    updated_at timestamptz NOT NULL DEFAULT now()
);
