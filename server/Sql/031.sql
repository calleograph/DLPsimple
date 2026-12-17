ALTER TABLE events ADD COLUMN account_name text NOT NULL DEFAULT '';
ALTER TABLE screenshots ADD COLUMN account_name text NOT NULL DEFAULT '';

UPDATE events SET account_name=account
WHERE account_name='' AND account<>'' AND account !~* '^S-1-[0-9]+(-[0-9]+)*$';
UPDATE screenshots SET account_name=account
WHERE account_name='' AND account<>'' AND account !~* '^S-1-[0-9]+(-[0-9]+)*$';

CREATE TABLE device_accounts (
    device_id uuid NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
    sid text NOT NULL,
    display_name text NOT NULL CHECK (char_length(display_name) BETWEEN 1 AND 160),
    updated_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (device_id, sid)
);

CREATE INDEX events_account_name_time ON events (lower(account_name), occurred_at DESC);
CREATE INDEX screenshots_account_name ON screenshots (lower(account_name));
