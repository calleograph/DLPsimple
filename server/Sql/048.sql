ALTER TABLE users ADD COLUMN pass_number text NOT NULL DEFAULT '';
CREATE UNIQUE INDEX users_pass_number ON users (lower(pass_number)) WHERE pass_number <> '';
CREATE TABLE skud_events (
    id uuid PRIMARY KEY,
    occurred_at timestamptz NOT NULL,
    turnstile text NOT NULL,
    card text NOT NULL,
    account_name text NOT NULL DEFAULT '',
    imported_by text NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    UNIQUE (occurred_at, turnstile, card)
);
CREATE INDEX skud_events_time ON skud_events (occurred_at DESC, id);
