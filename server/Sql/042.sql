ALTER TABLE settings ADD COLUMN recording_retention_days integer NOT NULL DEFAULT 7
    CHECK (recording_retention_days BETWEEN 1 AND 3650);

ALTER TABLE policies
    ADD COLUMN video_duration_seconds integer NOT NULL DEFAULT 10
        CHECK (video_duration_seconds BETWEEN 3 AND 60),
    ADD COLUMN video_interval_seconds integer NOT NULL DEFAULT 300
        CHECK (video_interval_seconds BETWEEN 30 AND 3600),
    ADD COLUMN video_frame_interval_ms integer NOT NULL DEFAULT 500
        CHECK (video_frame_interval_ms BETWEEN 200 AND 5000),
    ADD COLUMN video_jpeg_quality integer NOT NULL DEFAULT 55
        CHECK (video_jpeg_quality BETWEEN 40 AND 85),
    ADD COLUMN video_max_side integer NOT NULL DEFAULT 1280
        CHECK (video_max_side BETWEEN 800 AND 2560),
    ADD COLUMN video_max_bytes integer NOT NULL DEFAULT 4194304
        CHECK (video_max_bytes BETWEEN 65536 AND 8388608),
    ADD COLUMN video_target text NOT NULL DEFAULT 'screen'
        CHECK (video_target IN ('screen','window')),
    ADD COLUMN camera_duration_seconds integer NOT NULL DEFAULT 10
        CHECK (camera_duration_seconds BETWEEN 3 AND 60),
    ADD COLUMN camera_interval_seconds integer NOT NULL DEFAULT 300
        CHECK (camera_interval_seconds BETWEEN 30 AND 3600),
    ADD COLUMN camera_frame_interval_ms integer NOT NULL DEFAULT 500
        CHECK (camera_frame_interval_ms BETWEEN 200 AND 5000),
    ADD COLUMN camera_jpeg_quality integer NOT NULL DEFAULT 55
        CHECK (camera_jpeg_quality BETWEEN 40 AND 85),
    ADD COLUMN camera_max_side integer NOT NULL DEFAULT 1280
        CHECK (camera_max_side BETWEEN 800 AND 2560),
    ADD COLUMN camera_max_bytes integer NOT NULL DEFAULT 4194304
        CHECK (camera_max_bytes BETWEEN 65536 AND 8388608),
    ADD COLUMN microphone_duration_seconds integer NOT NULL DEFAULT 10
        CHECK (microphone_duration_seconds BETWEEN 3 AND 60),
    ADD COLUMN microphone_interval_seconds integer NOT NULL DEFAULT 300
        CHECK (microphone_interval_seconds BETWEEN 30 AND 3600),
    ADD COLUMN microphone_sample_rate integer NOT NULL DEFAULT 16000
        CHECK (microphone_sample_rate BETWEEN 8000 AND 48000),
    ADD COLUMN microphone_max_bytes integer NOT NULL DEFAULT 8388608
        CHECK (microphone_max_bytes BETWEEN 65536 AND 8388608);

CREATE TABLE recordings (
    id uuid PRIMARY KEY,
    device_id uuid NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
    event_id uuid NOT NULL REFERENCES events(id) ON DELETE CASCADE,
    category text NOT NULL CHECK (category IN ('video','camera','microphone')),
    source text NOT NULL,
    action text NOT NULL,
    account text NOT NULL DEFAULT '',
    account_name text NOT NULL DEFAULT '',
    session text NOT NULL DEFAULT '',
    application text NOT NULL DEFAULT '',
    duration_ms integer NOT NULL CHECK (duration_ms BETWEEN 1 AND 3600000),
    width integer NOT NULL DEFAULT 0 CHECK (width BETWEEN 0 AND 8192),
    height integer NOT NULL DEFAULT 0 CHECK (height BETWEEN 0 AND 8192),
    frames integer NOT NULL DEFAULT 0 CHECK (frames BETWEEN 0 AND 100000),
    format text NOT NULL CHECK (format IN ('dlpmedia','wav')),
    file_name text NOT NULL,
    media_type text NOT NULL,
    size integer NOT NULL CHECK (size BETWEEN 1 AND 8388608),
    sha256 text NOT NULL CHECK (sha256 ~ '^[0-9a-f]{64}$'),
    content_protected bytea NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    UNIQUE (event_id)
);

CREATE INDEX recordings_device_time ON recordings(device_id, created_at DESC);
CREATE INDEX recordings_event ON recordings(event_id);
