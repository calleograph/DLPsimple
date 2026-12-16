CREATE TABLE settings (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    organization text NOT NULL, timezone text NOT NULL DEFAULT 'UTC',
    retention_days integer NOT NULL DEFAULT 90 CHECK (retention_days BETWEEN 1 AND 3650),
    public_origin text NOT NULL DEFAULT ''
);
CREATE TABLE users (
    id uuid PRIMARY KEY, username text UNIQUE NOT NULL, password_hash text NOT NULL,
    role text NOT NULL CHECK (role IN ('owner','admin','analyst')), totp bytea NOT NULL,
    last_totp_step bigint NOT NULL DEFAULT -1, active boolean NOT NULL DEFAULT true,
    created_at timestamptz NOT NULL DEFAULT now()
);
CREATE TABLE audit (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    occurred_at timestamptz NOT NULL DEFAULT now(), actor text NOT NULL, action text NOT NULL, target text NOT NULL
);
CREATE INDEX audit_time ON audit (occurred_at DESC);
CREATE TABLE enrollment_tokens (
    digest bytea PRIMARY KEY, expires_at timestamptz NOT NULL, issued_by uuid NOT NULL REFERENCES users(id)
);
CREATE TABLE devices (
    id uuid PRIMARY KEY, secret_digest bytea UNIQUE NOT NULL, hostname text NOT NULL,
    os text NOT NULL, version text NOT NULL, registered_at timestamptz NOT NULL DEFAULT now(),
    last_seen timestamptz NOT NULL DEFAULT now(), policy_version integer NOT NULL DEFAULT 0,
    queue_depth integer NOT NULL DEFAULT 0, error text NOT NULL DEFAULT '',
    source_status jsonb NOT NULL DEFAULT '{}', revoked boolean NOT NULL DEFAULT false
);
CREATE TABLE policies (
    version integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    enabled boolean NOT NULL, categories text[] NOT NULL, applications text[] NOT NULL,
    contact text NOT NULL, description text NOT NULL, created_at timestamptz NOT NULL DEFAULT now(),
    author text NOT NULL
);
INSERT INTO policies (enabled,categories,applications,contact,description,author)
VALUES (true, ARRAY['session','application','process','powershell','administration','diagnostic','browser',
        'directory','corporate','security','test-screenshot','file','print','usb','keyboard','screen',
        'screen-events','screen-continuous','software-inventory','hardware-inventory'],
        ARRAY['*'], '', 'Корпоративный аудит рабочих станций', 'system');
CREATE TABLE events (
    id uuid PRIMARY KEY, device_id uuid NOT NULL REFERENCES devices(id) ON DELETE RESTRICT,
    occurred_at timestamptz NOT NULL, received_at timestamptz NOT NULL DEFAULT now(),
    category text NOT NULL, source text NOT NULL, account text, session text, action text NOT NULL,
    result text, context jsonb NOT NULL, context_protected bytea
);
CREATE INDEX events_time ON events (occurred_at DESC, id);
CREATE INDEX events_device_time ON events (device_id, occurred_at DESC);
CREATE INDEX events_category_time ON events (category, occurred_at DESC);
CREATE INDEX events_retention ON events (received_at);
CREATE TABLE cases (
    id uuid PRIMARY KEY, title text NOT NULL, description bytea NOT NULL, basis bytea NOT NULL,
    severity text NOT NULL CHECK (severity IN ('low','medium','high','critical')),
    status text NOT NULL DEFAULT 'open' CHECK (status IN ('open','review','closed')),
    starts_at timestamptz NOT NULL, ends_at timestamptz NOT NULL,
    findings bytea NOT NULL, created_at timestamptz NOT NULL DEFAULT now()
);
CREATE TABLE case_members (
    case_id uuid NOT NULL REFERENCES cases(id), user_id uuid NOT NULL REFERENCES users(id),
    PRIMARY KEY (case_id,user_id)
);
CREATE INDEX case_members_user ON case_members (user_id);
CREATE TABLE case_events (
    case_id uuid NOT NULL REFERENCES cases(id), event_id uuid NOT NULL REFERENCES events(id),
    PRIMARY KEY (case_id,event_id)
);
CREATE INDEX case_events_event ON case_events (event_id);
CREATE TABLE case_comments (
    id uuid PRIMARY KEY, case_id uuid NOT NULL REFERENCES cases(id), author text NOT NULL,
    kind text NOT NULL CHECK (kind IN ('fact','analysis','hypothesis')),
    content bytea NOT NULL, created_at timestamptz NOT NULL DEFAULT now()
);
CREATE TABLE materials (
    id uuid PRIMARY KEY, case_id uuid NOT NULL REFERENCES cases(id), event_id uuid,
    filename text NOT NULL, content_type text NOT NULL, sha256 text NOT NULL,
    size integer NOT NULL CHECK (size > 0), content_protected bytea NOT NULL,
    text_protected bytea, created_at timestamptz NOT NULL DEFAULT now(),
    FOREIGN KEY (case_id,event_id) REFERENCES case_events(case_id,event_id)
);
CREATE INDEX materials_case ON materials(case_id,created_at);
