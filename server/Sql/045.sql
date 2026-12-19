ALTER TABLE policies
    ADD COLUMN clipboard_files_enabled boolean NOT NULL DEFAULT false,
    ADD COLUMN clipboard_images_enabled boolean NOT NULL DEFAULT false;
