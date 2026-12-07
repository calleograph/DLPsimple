CREATE INDEX devices_hostname_prefix ON devices (lower(hostname) text_pattern_ops);
CREATE INDEX events_account_time ON events (lower(account) text_pattern_ops, occurred_at DESC, id);
CREATE INDEX materials_case_event ON materials (case_id, event_id, created_at, id) WHERE event_id IS NOT NULL;
