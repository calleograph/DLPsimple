ALTER TABLE devices DROP CONSTRAINT devices_source_kind_check;
ALTER TABLE devices ADD CHECK (source_kind IN (
    'windows','browser','wef','directory','corporate','security','exchange','keycloak','document-gateway'));

ALTER TABLE content_rules ADD COLUMN effect text NOT NULL DEFAULT 'detect'
    CHECK (effect='detect' OR (effect='block' AND category='file'));

CREATE TABLE document_gateways (
    device_id uuid PRIMARY KEY REFERENCES devices(id) ON DELETE CASCADE,
    integration_id uuid REFERENCES integration_settings(id) ON DELETE SET NULL
);

CREATE TABLE document_submissions (
    operation_id uuid PRIMARY KEY REFERENCES events(id) ON DELETE CASCADE,
    device_id uuid NOT NULL REFERENCES document_gateways(device_id),
    sha256 text NOT NULL CHECK (sha256 ~ '^[0-9a-f]{64}$'),
    media text NOT NULL,
    delivery text NOT NULL CHECK (delivery IN ('pending','blocked','transferred','unscannable')),
    policy_version integer NOT NULL,
    rule_ids uuid[] NOT NULL,
    result_event_id uuid NOT NULL UNIQUE
);
