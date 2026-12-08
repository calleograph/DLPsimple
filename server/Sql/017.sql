CREATE TABLE fleet_groups (
    name text PRIMARY KEY CHECK (char_length(name) BETWEEN 1 AND 80),
    parent_name text REFERENCES fleet_groups(name) ON DELETE RESTRICT,
    CHECK (parent_name IS NULL OR parent_name <> name)
);
CREATE INDEX fleet_groups_parent ON fleet_groups(parent_name);

INSERT INTO fleet_groups(name)
SELECT group_name FROM devices WHERE source_kind='windows' AND group_name<>''
UNION
SELECT group_name FROM policies WHERE group_name<>'';

CREATE TABLE windows_rollout_pilots (
    pilot_id uuid PRIMARY KEY REFERENCES windows_rollouts(id),
    main_group text NOT NULL CHECK (char_length(main_group) BETWEEN 1 AND 80),
    main_id uuid UNIQUE REFERENCES windows_rollouts(id)
);
