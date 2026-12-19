ALTER TABLE events
    ADD COLUMN initiator_account text,
    ADD COLUMN initiator_account_name text,
    ADD COLUMN initiator_session text,
    ADD COLUMN initiator_process_id integer,
    ADD COLUMN initiator_application text,
    ADD COLUMN initiator_source text;

ALTER TABLE events
    ADD CONSTRAINT events_initiator_source_check
        CHECK (initiator_source IS NULL OR initiator_source IN ('etw', 'print-owner', 'active-user-fallback')),
    ADD CONSTRAINT events_initiator_process_id_check
        CHECK (initiator_process_id IS NULL OR initiator_process_id > 0);
