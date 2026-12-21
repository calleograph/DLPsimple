CREATE TABLE storage_shares (
    id uuid PRIMARY KEY,
    name text NOT NULL,
    kind text NOT NULL CHECK (kind IN ('host', 'smb', 'nfs')),
    address text NOT NULL,
    username text NOT NULL DEFAULT '',
    credentials bytea,
    smb_version text NOT NULL DEFAULT '',
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now()
);
CREATE UNIQUE INDEX storage_shares_name ON storage_shares (lower(name));

ALTER TABLE file_stores ADD COLUMN share_id uuid REFERENCES storage_shares(id) ON DELETE RESTRICT;

CREATE TABLE backup_settings (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    enabled boolean NOT NULL DEFAULT false,
    time text NOT NULL DEFAULT '02:00' CHECK (time ~ '^([01][0-9]|2[0-3]):[0-5][0-9]$'),
    every_days integer NOT NULL DEFAULT 1 CHECK (every_days BETWEEN 1 AND 30),
    keep integer NOT NULL DEFAULT 4 CHECK (keep BETWEEN 1 AND 365),
    share_id uuid REFERENCES storage_shares(id) ON DELETE SET NULL,
    updated_at timestamptz NOT NULL DEFAULT now()
);
INSERT INTO backup_settings(singleton) VALUES (true) ON CONFLICT DO NOTHING;
