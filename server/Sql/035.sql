ALTER TABLE policies
    ADD COLUMN keyboard_applications text[] NOT NULL DEFAULT ARRAY['*']::text[],
    ADD COLUMN keyboard_excluded_applications text[] NOT NULL DEFAULT '{}'::text[];
