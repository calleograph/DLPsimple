ALTER TABLE policies
    ADD COLUMN command_line_capture_enabled boolean NOT NULL DEFAULT false;
