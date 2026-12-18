ALTER TABLE incidents
    ADD COLUMN priority text NOT NULL DEFAULT 'medium' CHECK (priority IN ('low','medium','high','critical')),
    ADD COLUMN group_name text NOT NULL DEFAULT '',
    ADD COLUMN archived_at timestamptz,
    ADD COLUMN archived_by text;

CREATE INDEX incidents_active_time ON incidents(created_at DESC) WHERE archived_at IS NULL;

CREATE TABLE report_definitions (
    id uuid PRIMARY KEY,
    name text NOT NULL,
    description text NOT NULL DEFAULT '',
    kind text NOT NULL CHECK (kind IN ('events','activity','worktime','incidents')),
    filters jsonb NOT NULL DEFAULT '{}'::jsonb,
    group_by text NOT NULL DEFAULT '',
    period_days integer NOT NULL DEFAULT 7 CHECK (period_days BETWEEN 1 AND 366),
    schedule_kind text NOT NULL DEFAULT 'none' CHECK (schedule_kind IN ('none','daily','weekly')),
    schedule_time text NOT NULL DEFAULT '08:00' CHECK (schedule_time ~ '^([01][0-9]|2[0-3]):[0-5][0-9]$'),
    schedule_weekday smallint NOT NULL DEFAULT 1 CHECK (schedule_weekday BETWEEN 1 AND 7),
    recipients text NOT NULL DEFAULT '',
    integration_id uuid REFERENCES integration_settings(id) ON DELETE SET NULL,
    next_run_at timestamptz,
    last_run_at timestamptz,
    last_status text NOT NULL DEFAULT 'never' CHECK (last_status IN ('never','ok','error')),
    last_message text NOT NULL DEFAULT '',
    created_at timestamptz NOT NULL DEFAULT now(),
    created_by text NOT NULL,
    updated_at timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX report_definitions_due ON report_definitions(next_run_at) WHERE schedule_kind <> 'none';

CREATE TABLE notifications (
    id uuid PRIMARY KEY,
    kind text NOT NULL CHECK (kind IN ('incident','device','integration','system')),
    severity text NOT NULL CHECK (severity IN ('info','warning','critical')),
    title text NOT NULL,
    body text NOT NULL DEFAULT '',
    target text NOT NULL DEFAULT '',
    dedupe_key text NOT NULL DEFAULT '',
    created_at timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX notifications_time ON notifications(created_at DESC, id DESC);
CREATE INDEX notifications_dedupe ON notifications(dedupe_key, created_at DESC);

CREATE TABLE notification_reads (
    notification_id uuid NOT NULL REFERENCES notifications(id) ON DELETE CASCADE,
    user_id uuid NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    read_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (notification_id, user_id)
);

CREATE TABLE retention_rules (
    id uuid PRIMARY KEY,
    name text NOT NULL,
    category text NOT NULL UNIQUE,
    days integer NOT NULL CHECK (days BETWEEN 1 AND 3650),
    enabled boolean NOT NULL DEFAULT true,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now()
);
