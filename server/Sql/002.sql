CREATE EXTENSION IF NOT EXISTS pg_trgm;
CREATE INDEX events_action_search ON events USING gin ((action || ' ' || coalesce(result, '')) gin_trgm_ops);
