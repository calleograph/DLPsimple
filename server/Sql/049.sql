ALTER TABLE policies
    ADD COLUMN silent_mode_enabled boolean NOT NULL DEFAULT false,
    ADD COLUMN tamper_protection_enabled boolean NOT NULL DEFAULT false;
