ALTER TABLE policies
    ADD COLUMN usb_mass_copy_enabled boolean NOT NULL DEFAULT false,
    ADD COLUMN usb_mass_copy_files integer NOT NULL DEFAULT 20
        CHECK (usb_mass_copy_files BETWEEN 2 AND 1000),
    ADD COLUMN usb_mass_copy_window_seconds integer NOT NULL DEFAULT 300
        CHECK (usb_mass_copy_window_seconds BETWEEN 10 AND 3600);
