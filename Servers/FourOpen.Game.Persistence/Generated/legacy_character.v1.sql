-- Generated P3 draft v1. Requires an existing isolated game schema.
CREATE TABLE game.legacy_character (
    world_id uuid NOT NULL,
    group_id smallint NOT NULL,
    character_id bigint NOT NULL,
    level smallint NOT NULL,
    map_id integer NOT NULL,
    hp bigint NOT NULL,
    mp bigint NOT NULL,
    revision bigint NOT NULL,
    CONSTRAINT pk_legacy_character PRIMARY KEY (world_id, group_id, character_id),
    CONSTRAINT ck_legacy_character_world_id CHECK (world_id <> '00000000-0000-0000-0000-000000000000'::uuid),
    CONSTRAINT ck_legacy_character_group_id CHECK (group_id BETWEEN 1 AND 255),
    CONSTRAINT ck_legacy_character_character_id CHECK (character_id BETWEEN 1 AND 4294967295),
    CONSTRAINT ck_legacy_character_level CHECK (level BETWEEN 0 AND 255),
    CONSTRAINT ck_legacy_character_map_id CHECK (map_id BETWEEN 0 AND 65535),
    CONSTRAINT ck_legacy_character_hp CHECK (hp BETWEEN 0 AND 4294967295),
    CONSTRAINT ck_legacy_character_mp CHECK (mp BETWEEN 0 AND 4294967295),
    CONSTRAINT ck_legacy_character_revision CHECK (revision BETWEEN 1 AND 9223372036854775807)
);
