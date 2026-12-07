ALTER TABLE users ADD COLUMN auth_version bigint NOT NULL DEFAULT 0;
ALTER TABLE integration_settings
    ADD COLUMN last_stage text CHECK (last_stage IN ('address','bind','search','complete')),
    ADD COLUMN last_message text CHECK (length(last_message) <= 500);
