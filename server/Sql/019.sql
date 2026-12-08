CREATE TABLE directory_user_links (
    user_id uuid PRIMARY KEY REFERENCES users(id) ON DELETE CASCADE,
    integration_id uuid NOT NULL REFERENCES integration_settings(id) ON DELETE RESTRICT,
    external_id uuid NOT NULL,
    UNIQUE(integration_id,external_id)
);
