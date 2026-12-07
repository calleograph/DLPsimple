ALTER TABLE devices ALTER COLUMN last_seen DROP DEFAULT, ALTER COLUMN last_seen DROP NOT NULL;
UPDATE devices SET last_seen=NULL WHERE last_seen=registered_at;

CREATE TABLE windows_deployment_keys (
    device_id uuid PRIMARY KEY REFERENCES devices(id), digest bytea UNIQUE NOT NULL, created_at timestamptz NOT NULL DEFAULT now()
);
CREATE TABLE windows_rollouts (
    id uuid PRIMARY KEY, group_name text NOT NULL, package_name text NOT NULL, version text NOT NULL,
    sha256 text NOT NULL, starts_at timestamptz NOT NULL, expires_at timestamptz NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(), stopped_at timestamptz,
    CHECK (expires_at>starts_at)
);
CREATE INDEX windows_rollouts_group_time ON windows_rollouts(group_name,created_at DESC);
