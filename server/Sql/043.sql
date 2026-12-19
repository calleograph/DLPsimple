ALTER TABLE devices DROP CONSTRAINT devices_source_kind_check;
ALTER TABLE devices ADD CHECK (source_kind IN (
    'windows','browser','wef','directory','corporate','security','exchange','keycloak',
    'document-gateway','postfix-milter','linux','macos'));

ALTER TABLE policies
    ADD COLUMN unix_paths text[] NOT NULL DEFAULT '{}',
    ADD COLUMN unix_log_paths text[] NOT NULL DEFAULT '{}',
    ADD COLUMN unix_excluded_applications text[] NOT NULL DEFAULT '{}';
