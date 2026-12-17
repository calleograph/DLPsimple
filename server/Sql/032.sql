ALTER TABLE workstation_observations DROP CONSTRAINT workstation_observations_duration_ms_check;
ALTER TABLE workstation_observations ADD CONSTRAINT workstation_observations_duration_ms_check
    CHECK(duration_ms BETWEEN 1 AND 1200000);
