ALTER TABLE devices ADD COLUMN last_heartbeat_at timestamptz;
ALTER TABLE devices DROP CONSTRAINT devices_source_kind_check;
ALTER TABLE devices ADD CHECK (source_kind IN ('windows','browser','wef','directory','corporate','security','exchange','keycloak'));

CREATE TABLE workstation_observations (
    event_id uuid PRIMARY KEY REFERENCES events(id) ON DELETE CASCADE,
    duration_ms integer NOT NULL CHECK(duration_ms BETWEEN 1 AND 60000),
    activity_state text NOT NULL CHECK(activity_state IN ('active','idle','unknown')),
    application text NOT NULL
);
