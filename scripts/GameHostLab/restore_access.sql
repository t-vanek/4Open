-- Run as postgres with psql -XqAt on both sides of the isolated PG17 restore.
\set ON_ERROR_STOP on
BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL search_path = pg_catalog;

DO $check$
DECLARE
    app constant oid := 'four_open_lab'::regrole;
    authority constant oid := 'runtime.authority'::regclass;
    target text;
BEGIN
    IF NOT EXISTS (SELECT FROM pg_roles WHERE oid = app AND rolcanlogin AND rolinherit
                   AND rolconnlimit = -1 AND rolvaliduntil IS NULL
                   AND NOT (rolsuper OR rolcreatedb OR rolcreaterole OR rolreplication OR rolbypassrls))
       OR EXISTS (SELECT FROM pg_auth_members WHERE member = app OR roleid = app)
    THEN RAISE EXCEPTION 'Unexpected lab login or membership'; END IF;

    -- CONNECT must be granted directly to the lab role, with no access via PUBLIC.
    IF NOT has_database_privilege(app, current_database(), 'CONNECT')
       OR has_database_privilege(app, current_database(), 'CREATE, TEMPORARY, CONNECT WITH GRANT OPTION')
       OR EXISTS (SELECT FROM pg_database d, LATERAL aclexplode(coalesce(d.datacl, acldefault('d', d.datdba))) a
                  WHERE d.datname = current_database() AND a.grantee = 0)
       OR has_schema_privilege(app, 'public', 'CREATE')
       OR has_schema_privilege(app, 'identity', 'USAGE, CREATE')
    THEN RAISE EXCEPTION 'Unexpected database or schema access'; END IF;

    FOREACH target IN ARRAY ARRAY['game', 'economy', 'runtime', 'operations'] LOOP
        IF NOT has_schema_privilege(app, target, 'USAGE')
           OR has_schema_privilege(app, target, 'CREATE, USAGE WITH GRANT OPTION')
        THEN RAISE EXCEPTION 'Expected usage only on schema %', target; END IF;
    END LOOP;
    FOREACH target IN ARRAY ARRAY['identity.worlds', 'operations.schema_versions'] LOOP
        IF has_table_privilege(app, target, 'SELECT, INSERT, UPDATE, DELETE, TRUNCATE, REFERENCES, TRIGGER, MAINTAIN')
           OR has_any_column_privilege(app, target, 'SELECT, INSERT, UPDATE, REFERENCES')
        THEN RAISE EXCEPTION 'Unexpected access to %', target; END IF;
    END LOOP;

    -- FOR SHARE needs one updatable column. RLS must still prohibit every row change.
    IF NOT has_table_privilege(app, authority, 'SELECT')
       OR has_table_privilege(app, authority, 'INSERT, UPDATE, DELETE, TRUNCATE, REFERENCES, TRIGGER, MAINTAIN')
       OR has_any_column_privilege(app, authority, 'INSERT, REFERENCES, SELECT WITH GRANT OPTION, UPDATE WITH GRANT OPTION')
       OR NOT has_column_privilege(app, authority, 'world_id', 'UPDATE')
       OR EXISTS (SELECT FROM pg_attribute WHERE attrelid = authority AND attnum > 0 AND NOT attisdropped
                  AND attname <> 'world_id' AND has_column_privilege(app, authority, attnum, 'UPDATE'))
       OR NOT EXISTS (SELECT FROM pg_class WHERE oid = authority AND relrowsecurity AND relowner <> app)
       OR (SELECT count(*) FROM pg_policy WHERE polrelid = authority) <> 1
       OR NOT EXISTS (SELECT FROM pg_policy WHERE polrelid = authority AND polname = 'journey_lock'
                      AND polpermissive AND polcmd = '*' AND polroles = ARRAY[app]
                      AND pg_get_expr(polqual, polrelid) = 'true'
                      AND pg_get_expr(polwithcheck, polrelid) = 'false')
    THEN RAISE EXCEPTION 'Expected lock-only access to runtime.authority'; END IF;
END
$check$;

-- Hash direct and PUBLIC grants by logical name. The destination database name, OIDs,
-- physical column order and the order in which the ACLs were restored may differ.
WITH namespaces AS (
    SELECT oid, nspname, nspacl FROM pg_namespace
     WHERE nspname !~ '^pg_' AND nspname <> 'information_schema'
), relations AS (
    SELECT c.oid, n.nspname, c.relname, c.relacl FROM namespaces n JOIN pg_class c ON c.relnamespace = n.oid
), objects(path, permissions) AS (
    SELECT jsonb_build_array('database'), datacl FROM pg_database WHERE datname = current_database()
    UNION ALL SELECT jsonb_build_array('schema', nspname), nspacl FROM namespaces
    UNION ALL SELECT jsonb_build_array('relation', nspname, relname), relacl FROM relations
    UNION ALL SELECT jsonb_build_array('column', r.nspname, r.relname, a.attname), a.attacl
                FROM relations r JOIN pg_attribute a ON a.attrelid = r.oid
               WHERE a.attnum > 0 AND NOT a.attisdropped
), grant_entries AS (
    SELECT jsonb_build_array(path, p.grantee = 0, p.privilege_type, p.is_grantable)::text AS entry
      FROM objects CROSS JOIN LATERAL aclexplode(permissions) p
     WHERE p.grantee = 0 OR p.grantee = 'four_open_lab'::regrole
)
SELECT encode(sha256(convert_to(string_agg(entry, E'\n' ORDER BY entry COLLATE "C"), 'UTF8')), 'hex')
  FROM grant_entries;
COMMIT;
