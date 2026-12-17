-- Once, as the migration role, immediately after 001_local.sql in the disposable lab.
\set ON_ERROR_STOP on
\getenv lab_password FOUROPEN_LAB_PASSWORD
\set world '5e5bbf72-7640-4281-a7bf-e737957d724d'

BEGIN;
DO $$
BEGIN
    IF current_database() <> 'fouropen_lab'
       OR (SELECT array_agg(version) FROM operations.schema_versions) IS DISTINCT FROM ARRAY[1]
       OR EXISTS (SELECT FROM identity.worlds) THEN
        RAISE EXCEPTION 'Expected an empty fouropen_lab with schema version 1';
    END IF;
END $$;

CREATE ROLE four_open_lab LOGIN PASSWORD :'lab_password';
\unset lab_password
REVOKE ALL ON DATABASE fouropen_lab FROM PUBLIC;
GRANT CONNECT ON DATABASE fouropen_lab TO four_open_lab;
REVOKE CREATE ON SCHEMA public FROM PUBLIC;
GRANT USAGE ON SCHEMA game, economy, runtime, operations TO four_open_lab;

-- FOR SHARE in RequireAuthorityAsync needs UPDATE on at least one column.
-- Permit the lock while forbidding changes to the authority itself.
ALTER TABLE runtime.authority ENABLE ROW LEVEL SECURITY;
CREATE POLICY journey_lock ON runtime.authority TO four_open_lab USING (true) WITH CHECK (false);
GRANT SELECT, UPDATE (world_id) ON runtime.authority TO four_open_lab;
GRANT SELECT, INSERT, UPDATE (version) ON runtime.streams TO four_open_lab;
GRANT SELECT, INSERT, UPDATE (generation, layout, payload, digest) ON runtime.snapshots TO four_open_lab;
GRANT SELECT, INSERT ON runtime.events, operations.receipts, operations.inbox,
    game.notifications, game.mail, economy.reward_claims TO four_open_lab;
GRANT SELECT, INSERT, UPDATE (delivered) ON operations.outbox TO four_open_lab;
GRANT SELECT, UPDATE (coins, inventory_version) ON game.players TO four_open_lab;
GRANT SELECT, UPDATE (owner_id, slot, version) ON economy.items TO four_open_lab;
GRANT SELECT, UPDATE (consumed) ON economy.trade_agreements TO four_open_lab;
GRANT SELECT, UPDATE (completed, version) ON game.quest_runs TO four_open_lab;

INSERT INTO identity.worlds (world_id) VALUES (:'world');
INSERT INTO runtime.authority (world_id, region, owner_id, generation, active, valid_until)
VALUES (:'world', 'empty-a', 'host-a', 1, true, clock_timestamp() + interval '1 hour');
INSERT INTO game.players (world_id, character_id, region, coins, inventory_version, capacity)
VALUES (:'world', 1, 'empty-a', 100, 1, 8), (:'world', 2, 'empty-a', 200, 1, 8);
INSERT INTO economy.items (world_id, item_id, owner_id, slot) VALUES (:'world', 417, 1, 0);
INSERT INTO economy.trade_agreements
    (world_id, agreement_id, seller_id, buyer_id, seller_approved, buyer_approved,
     seller_version, buyer_version, item_id, item_version, target_slot, price)
VALUES (:'world', '11111111-1111-4111-8111-111111111111', 1, 2, true, true, 1, 1, 417, 1, 2, 30);
INSERT INTO game.quest_runs (world_id, run_id, character_id, quest_id, version,
                             eligible, reward_index, reward_id, quantity)
VALUES (:'world', '22222222-2222-4222-8222-222222222222', 1, 17, 1, true, 0, 901, 3);
COMMIT;
