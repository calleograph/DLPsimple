ALTER TABLE devices ADD COLUMN group_name text NOT NULL DEFAULT '';
ALTER TABLE enrollment_tokens ADD COLUMN group_name text NOT NULL DEFAULT '';
ALTER TABLE policies ADD COLUMN group_name text NOT NULL DEFAULT '';
ALTER TABLE policies ADD COLUMN content_fields text[] NOT NULL DEFAULT ARRAY[]::text[];
CREATE INDEX policies_scope_version ON policies(group_name,version DESC);
