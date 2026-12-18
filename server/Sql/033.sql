ALTER TABLE content_rules
    ADD COLUMN logic text NOT NULL DEFAULT 'all' CHECK (logic IN ('all', 'any')),
    ADD COLUMN group_name text NOT NULL DEFAULT '',
    ADD COLUMN description text NOT NULL DEFAULT '';

ALTER TABLE incidents
    ADD COLUMN assignee text NOT NULL DEFAULT '',
    ADD COLUMN resolution text NOT NULL DEFAULT '',
    ADD COLUMN updated_at timestamptz NOT NULL DEFAULT now(),
    ADD COLUMN closed_at timestamptz;

CREATE TABLE incident_comments (
    id uuid PRIMARY KEY,
    incident_id uuid NOT NULL REFERENCES incidents(id) ON DELETE CASCADE,
    author text NOT NULL,
    body text NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX incident_comments_incident ON incident_comments(incident_id, created_at, id);
