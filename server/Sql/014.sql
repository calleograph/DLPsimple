ALTER TABLE integration_settings ADD COLUMN last_flow_at timestamptz;
ALTER TABLE integration_settings ADD COLUMN last_flow_status text;
ALTER TABLE integration_settings ADD COLUMN last_flow_operation text;

CREATE TABLE material_s3_copies (
    material_id uuid PRIMARY KEY REFERENCES materials(id) ON DELETE CASCADE,
    integration_id uuid NOT NULL REFERENCES integration_settings(id) ON DELETE RESTRICT,
    copied_at timestamptz NOT NULL DEFAULT now()
);
