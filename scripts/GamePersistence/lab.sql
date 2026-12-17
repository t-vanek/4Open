-- Only the isolated test runner installs this observer. It captures the outer
-- transaction id, including when EF Core uses a subtransaction for a savepoint.
\getenv lab_password FOUROPEN_LAB_PASSWORD
CREATE ROLE four_open_lab LOGIN PASSWORD :'lab_password';
REVOKE CREATE ON SCHEMA public FROM PUBLIC;
REVOKE TEMP ON DATABASE fouropen_lab FROM PUBLIC;
GRANT USAGE ON SCHEMA identity, game, economy, operations, runtime TO four_open_lab;
GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA identity, game, economy, operations, runtime TO four_open_lab;
REVOKE INSERT, UPDATE, DELETE ON operations.schema_versions FROM four_open_lab;

CREATE TABLE operations.lab_transactions (
    world_id uuid NOT NULL, relation text NOT NULL, pid integer NOT NULL, txid bigint NOT NULL
);
GRANT INSERT, SELECT ON operations.lab_transactions TO four_open_lab;
CREATE FUNCTION operations.observe_lab_write() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    INSERT INTO operations.lab_transactions VALUES (NEW.world_id, TG_TABLE_NAME, pg_backend_pid(), txid_current());
    RETURN NEW;
END $$;
CREATE TRIGGER observe_quest AFTER UPDATE ON game.quest_runs
    FOR EACH ROW EXECUTE FUNCTION operations.observe_lab_write();
CREATE TRIGGER observe_mail AFTER INSERT ON game.mail
    FOR EACH ROW EXECUTE FUNCTION operations.observe_lab_write();
