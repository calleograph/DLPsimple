ALTER TABLE materials ADD COLUMN source_device_id uuid REFERENCES devices(id) ON DELETE SET NULL;

CREATE TABLE visual_upload_tickets (
    digest bytea PRIMARY KEY,
    case_id uuid NOT NULL REFERENCES cases(id) ON DELETE CASCADE,
    event_id uuid NOT NULL REFERENCES events(id) ON DELETE CASCADE,
    device_id uuid NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
    approved_by uuid NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    expires_at timestamptz NOT NULL
);
CREATE INDEX visual_upload_tickets_expiry ON visual_upload_tickets(expires_at);
