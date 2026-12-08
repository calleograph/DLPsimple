ALTER TABLE devices DROP CONSTRAINT devices_source_kind_check;
ALTER TABLE devices ADD CHECK (source_kind IN ('windows','browser','wef','directory','corporate','security','exchange')),
    ADD COLUMN last_event_received_at timestamptz,
    ADD COLUMN exchange_scope text CHECK (exchange_scope ~ '^[a-z0-9][a-z0-9._-]{0,47}$'),
    ADD CHECK ((source_kind='exchange')=(exchange_scope IS NOT NULL));
