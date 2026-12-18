ALTER TABLE policies
    ADD COLUMN network_excluded_applications text[] NOT NULL DEFAULT '{}',
    ADD COLUMN network_excluded_domains text[] NOT NULL DEFAULT '{}',
    ADD COLUMN network_max_events_per_minute integer NOT NULL DEFAULT 300
        CHECK (network_max_events_per_minute BETWEEN 30 AND 600),
    ADD COLUMN web_communication_hosts text[] NOT NULL DEFAULT '{}';
