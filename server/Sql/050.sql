ALTER TABLE policies
    ADD COLUMN watermark_opacity integer NOT NULL DEFAULT 96
        CHECK (watermark_opacity BETWEEN 0 AND 255),
    ADD COLUMN watermark_font_size integer NOT NULL DEFAULT 24
        CHECK (watermark_font_size BETWEEN 10 AND 80),
    ADD COLUMN watermark_angle integer NOT NULL DEFAULT 30
        CHECK (watermark_angle BETWEEN 0 AND 90),
    ADD COLUMN watermark_refresh_seconds integer NOT NULL DEFAULT 60
        CHECK (watermark_refresh_seconds BETWEEN 60 AND 1800),
    ADD COLUMN conference_applications text[] NOT NULL DEFAULT '{}';
