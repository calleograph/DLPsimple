ALTER TABLE devices DROP CONSTRAINT devices_source_kind_check;
ALTER TABLE devices ADD CHECK (source_kind IN (
    'windows','browser','wef','directory','corporate','security','exchange','keycloak','document-gateway','postfix-milter'));

CREATE TABLE mail_attachments (
    operation_id uuid PRIMARY KEY REFERENCES events(id) ON DELETE CASCADE,
    device_id uuid NOT NULL REFERENCES devices(id),
    sha256 text NOT NULL CHECK (sha256 ~ '^[0-9a-f]{64}$'),
    media text NOT NULL,
    route text NOT NULL,
    decision text NOT NULL CHECK (decision IN ('allowed','blocked','unscannable')),
    policy_version integer NOT NULL,
    rule_ids uuid[] NOT NULL
);
