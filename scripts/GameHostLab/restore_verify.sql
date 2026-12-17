-- Compare the source and restored lab with psql -XqAt while writers are stopped.
\set ON_ERROR_STOP on
\set QUIET on
BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL search_path = pg_catalog;
SET LOCAL row_security = off;
SET LOCAL TIME ZONE 'UTC';
SET LOCAL DateStyle = 'ISO, YMD';
SET LOCAL bytea_output = 'hex';

DO $verify$
DECLARE
    schemas constant text[] := ARRAY['identity', 'game', 'economy', 'runtime', 'operations'];
    obj record;
    contents bytea;
    manifest bytea := ''::bytea;
BEGIN
    IF (SELECT count(*) FROM pg_namespace WHERE nspname::text = ANY(schemas)) <> cardinality(schemas)
    THEN RAISE EXCEPTION 'Missing 4Open lab schema'; END IF;

    FOR obj IN
        SELECT n.nspname, c.relname, c.relkind
          FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
         WHERE n.nspname::text = ANY(schemas) AND c.relkind IN ('r', 'p', 'S') AND NOT c.relispartition
         ORDER BY n.nspname::text COLLATE "C", c.relname::text COLLATE "C"
    LOOP
        IF obj.relkind = 'S' THEN
            -- pg_dump preserves these fields, not the sequence's WAL bookkeeping.
            EXECUTE format($sql$
                SELECT sha256(convert_to(jsonb_build_array(last_value, is_called)::text, 'UTF8'))
                  FROM %I.%I
            $sql$, obj.nspname, obj.relname) INTO STRICT contents;
        ELSE
            -- Hash each logical row, retaining duplicates. A partitioned parent
            -- supplies all its rows once, regardless of their physical placement.
            EXECUTE format($sql$
                SELECT sha256(coalesce(string_agg(h, ''::bytea ORDER BY h), ''::bytea))
                  FROM (SELECT sha256(convert_to(to_jsonb(t)::text, 'UTF8')) AS h
                          FROM %s%I.%I AS t) AS rows
            $sql$, CASE WHEN obj.relkind = 'r' THEN 'ONLY ' ELSE '' END,
                   obj.nspname, obj.relname) INTO STRICT contents;
        END IF;
        -- Two fixed-width digests per object, including empty tables.
        manifest := manifest || sha256(convert_to(jsonb_build_array(
            obj.nspname, obj.relname, obj.relkind = 'S')::text, 'UTF8')) || contents;
    END LOOP;
    IF length(manifest) = 0 THEN RAISE EXCEPTION 'No 4Open lab tables'; END IF;
    PERFORM set_config('fouropen_lab.restore_digest', encode(sha256(manifest), 'hex'), true);
END
$verify$;
SELECT current_setting('fouropen_lab.restore_digest');
COMMIT;
