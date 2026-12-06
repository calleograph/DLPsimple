ALTER TABLE devices ADD COLUMN source_kind text NOT NULL DEFAULT 'windows'
  CHECK (source_kind IN ('windows','browser','wef','directory','corporate','security'));
CREATE TABLE content_rules (
  id uuid PRIMARY KEY, label text NOT NULL,
  category text NOT NULL, field text NOT NULL, mode text NOT NULL CHECK (mode IN ('equals','contains','regex')),
  pattern text NOT NULL, conditions jsonb NOT NULL DEFAULT '[]', enabled boolean NOT NULL,
  severity text NOT NULL CHECK (severity IN ('low','medium','high','critical')),
  created_at timestamptz NOT NULL DEFAULT now()
);
CREATE TABLE incidents (
  id uuid PRIMARY KEY, rule_id uuid NOT NULL REFERENCES content_rules(id), rule_label text NOT NULL,
  event_id uuid NOT NULL REFERENCES events(id) ON DELETE CASCADE,
  severity text NOT NULL, created_at timestamptz NOT NULL DEFAULT now(),
  status text NOT NULL DEFAULT 'new' CHECK (status IN ('new','review','resolved')),
  UNIQUE(rule_id,event_id)
);
CREATE INDEX incidents_time ON incidents(created_at DESC);
CREATE TABLE integration_settings (
  id uuid PRIMARY KEY, name text NOT NULL, kind text NOT NULL,
  endpoint text NOT NULL, configuration bytea NOT NULL,
  tested_at timestamptz, status text NOT NULL DEFAULT 'not_tested',
  created_at timestamptz NOT NULL DEFAULT now()
);
