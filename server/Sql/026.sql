CREATE TABLE file_stores (
    id uuid PRIMARY KEY,
    name text NOT NULL,
    kind text NOT NULL CHECK (kind IN ('local', 'mounted', 'smb')),
    address text NOT NULL,
    credentials bytea NOT NULL,
    revision integer NOT NULL DEFAULT 1,
    checked_at timestamptz,
    check_status text CHECK (check_status IN ('ok', 'error')),
    check_message text
);
CREATE UNIQUE INDEX file_stores_name ON file_stores (lower(name));

CREATE TABLE file_store_assignments (
    format text PRIMARY KEY CHECK (format IN ('png', 'pdf', 'txt')),
    storage_id uuid NOT NULL REFERENCES file_stores(id)
);
CREATE INDEX file_store_assignments_storage ON file_store_assignments(storage_id);

ALTER TABLE materials ALTER COLUMN content_protected DROP NOT NULL;
ALTER TABLE materials ADD COLUMN storage_id uuid REFERENCES file_stores(id);
ALTER TABLE materials ADD COLUMN storage_key uuid;
ALTER TABLE materials ADD CONSTRAINT materials_storage_location CHECK (
    (storage_id IS NULL AND storage_key IS NULL AND content_protected IS NOT NULL)
    OR
    (storage_id IS NOT NULL AND storage_key IS NOT NULL AND content_protected IS NULL AND source_device_id IS NULL)
);
CREATE UNIQUE INDEX materials_storage_object ON materials(storage_id, storage_key) WHERE storage_id IS NOT NULL;

CREATE TABLE file_storage_previous (
    id uuid PRIMARY KEY,
    material_id uuid NOT NULL REFERENCES materials(id) ON DELETE RESTRICT,
    storage_id uuid REFERENCES file_stores(id) ON DELETE RESTRICT,
    storage_key uuid,
    content_protected bytea,
    created_at timestamptz NOT NULL DEFAULT now(),
    CHECK (
        (storage_id IS NULL AND storage_key IS NULL AND content_protected IS NOT NULL)
        OR
        (storage_id IS NOT NULL AND storage_key IS NOT NULL AND content_protected IS NULL)
    )
);
CREATE INDEX file_storage_previous_material ON file_storage_previous(material_id, created_at);
CREATE INDEX file_storage_previous_storage ON file_storage_previous(storage_id) WHERE storage_id IS NOT NULL;

CREATE TABLE file_storage_cleanup (
    storage_id uuid NOT NULL REFERENCES file_stores(id) ON DELETE RESTRICT,
    storage_key uuid NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (storage_id, storage_key)
);
