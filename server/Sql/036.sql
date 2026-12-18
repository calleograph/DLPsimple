ALTER TABLE content_rules DROP CONSTRAINT content_rules_mode_check;
ALTER TABLE content_rules ADD CONSTRAINT content_rules_mode_check
    CHECK (mode IN ('equals','contains','regex','dictionary','detector'));
