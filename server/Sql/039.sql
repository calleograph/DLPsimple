ALTER TABLE policies
    ADD COLUMN usb_control_enabled boolean NOT NULL DEFAULT false,
    ADD COLUMN usb_control_mode text NOT NULL DEFAULT 'monitor'
        CHECK (usb_control_mode IN ('monitor','block','readonly')),
    ADD COLUMN usb_allowed_devices text[] NOT NULL DEFAULT '{}',
    ADD COLUMN usb_allowed_classes text[] NOT NULL DEFAULT '{}',
    ADD COLUMN usb_excepted_users text[] NOT NULL DEFAULT '{}';

CREATE TABLE external_media (
    id uuid PRIMARY KEY,
    volume_serial text NOT NULL,
    hardware_serial text NOT NULL DEFAULT '',
    device_instance_id text NOT NULL DEFAULT '',
    vid_pid text NOT NULL DEFAULT '',
    device_class text NOT NULL DEFAULT 'unknown'
        CHECK (device_class IN ('flash','external-disk','cd-dvd','mtp','unknown')),
    volume_label text NOT NULL DEFAULT '',
    file_system text NOT NULL DEFAULT '',
    size_bytes bigint NOT NULL DEFAULT 0 CHECK (size_bytes >= 0),
    first_seen timestamptz NOT NULL DEFAULT now(),
    last_seen timestamptz NOT NULL DEFAULT now(),
    last_device_id uuid REFERENCES devices(id) ON DELETE SET NULL,
    last_hostname text NOT NULL DEFAULT '',
    last_account text NOT NULL DEFAULT '',
    owner_label text NOT NULL DEFAULT '',
    description text NOT NULL DEFAULT '',
    access_mode text NOT NULL DEFAULT 'default'
        CHECK (access_mode IN ('default','allow','readonly','block')),
    UNIQUE (volume_serial, hardware_serial)
);

CREATE INDEX external_media_last_seen ON external_media(last_seen DESC);
