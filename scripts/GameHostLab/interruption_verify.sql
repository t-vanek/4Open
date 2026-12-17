-- Source-only crash test. Run with psql -XAt -v stage=... after the blocked
-- transaction has rolled back and again after the host rejects partial state.
\set ON_ERROR_STOP on
\set QUIET on
BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL search_path = pg_catalog;
SET LOCAL TIME ZONE 'UTC';
SET LOCAL DateStyle = 'ISO, YMD';
SET LOCAL bytea_output = 'hex';
SET LOCAL fouropen_lab.stage = :'stage';

DO $verify$
DECLARE
    phase constant text := current_setting('fouropen_lab.stage');
    moves constant int := CASE phase WHEN 'movement' THEN 2 ELSE 4 END;
    sold constant int := (phase IN ('quest', 'delivery', 'ack'))::int;
    rewarded constant int := (phase IN ('delivery', 'ack'))::int;
    received constant int := (phase = 'ack')::int;
    world constant uuid := '5e5bbf72-7640-4281-a7bf-e737957d724d';
    sale constant uuid := '10000000-0000-4000-8000-000000000005';
    quest constant uuid := '10000000-0000-4000-8000-000000000006';
    movement constant text := 'movement/' || upper(encode(sha256(convert_to(
        format('["%s","lab","europe",0,1,0,0]', world), 'UTF8')), 'hex'));
    relation text;
    expected int;
    contents jsonb;
    proof jsonb := '{}';
BEGIN
    IF current_database() <> 'fouropen_lab' OR phase NOT IN ('movement','trade','quest','delivery','ack')
    THEN RAISE EXCEPTION 'Invalid interruption test database or stage'; END IF;

    -- Same ordered projection as journey_verify.sql. Empty tables count too.
    FOR relation, expected IN VALUES
        ('operations.schema_versions', 1), ('identity.worlds', 1), ('runtime.authority', 1),
        ('game.players', 2), ('economy.items', 1), ('economy.trade_agreements', 1),
        ('game.quest_runs', 1), ('economy.reward_claims', rewarded), ('game.mail', rewarded),
        ('runtime.streams', 1 + 2*sold), ('runtime.events', moves + 2*sold + rewarded), ('runtime.snapshots', 1),
        ('operations.receipts', moves + sold + rewarded), ('operations.outbox', sold + rewarded),
        ('operations.inbox', received), ('game.notifications', received)
    LOOP
        EXECUTE format('SELECT coalesce(jsonb_agg(jsonb_build_array(t.xmin::text, to_jsonb(t))
                            ORDER BY to_jsonb(t)::text COLLATE "C"), ''[]''::jsonb) FROM %s AS t', relation::regclass)
           INTO contents;
        IF jsonb_array_length(contents) <> expected THEN
            RAISE EXCEPTION 'At % expected % rows in %', phase, expected, relation;
        END IF;
        proof := proof || jsonb_build_object(relation, contents);
    END LOOP;

    IF (SELECT version FROM operations.schema_versions) <> 1
       OR NOT EXISTS (SELECT FROM runtime.authority WHERE world_id = world AND region = 'empty-a'
                      AND owner_id = 'host-a' AND generation = 1 AND active AND valid_until > clock_timestamp())
       OR NOT EXISTS (SELECT FROM runtime.streams WHERE stream_id = movement AND version = moves
                      AND authority_region = 'empty-a' AND layout_digest IS NOT NULL)
       OR NOT EXISTS (SELECT FROM runtime.snapshots WHERE stream_id = movement AND version = 2 AND layout = 1
                      AND generation = 1 AND digest = sha256(payload)
                      AND convert_from(payload,'UTF8')::jsonb @> '{"Data":{"Sequence":2,"Step":2,"ElapsedMs":2000}}')
       OR EXISTS (SELECT FROM runtime.events WHERE generation <> 1 OR schema_version <> 1 OR digest <> sha256(payload))
       OR (SELECT count(*) FROM runtime.events e JOIN operations.receipts r USING (world_id, operation_id)
           JOIN (VALUES (1,1,63,'west'), (2,2,192,'east'), (3,1,128,'east'), (4,2,64,'west'))
                AS m(seq, player, x, area) ON e.version = m.seq AND m.seq <= moves
           WHERE e.stream_id = movement AND e.step = m.seq AND e.event_index = 0 AND r.kind = 'move'
             AND e.operation_id = ('10000000-0000-4000-8000-00000000000' || m.seq)::uuid
             AND r.actor_id = m.player AND r.stream_version = m.seq AND r.fingerprint = e.digest
             AND convert_from(e.payload,'UTF8')::jsonb #>> '{Data,Position,X}' = m.x::text
             AND convert_from(e.payload,'UTF8')::jsonb #>> '{Data,Owner,Name}' = m.area) <> moves
    THEN RAISE EXCEPTION 'Invalid committed movement prefix at %', phase; END IF;

    IF (SELECT count(*) FROM game.players WHERE inventory_version = 1 + sold AND region = 'empty-a' AND capacity = 8
        AND (character_id, coins) IN ((1, 100 + 30*sold), (2, 200 - 30*sold))) <> 2
       OR NOT EXISTS (SELECT FROM economy.items WHERE item_id = 417 AND owner_id = 1 + sold AND slot = 2*sold
                      AND quantity = 1 AND version = 1 + sold)
       OR NOT EXISTS (SELECT FROM economy.trade_agreements WHERE agreement_id = '11111111-1111-4111-8111-111111111111'
                      AND consumed = (sold = 1) AND seller_id = 1 AND buyer_id = 2 AND item_id = 417 AND price = 30)
       OR NOT EXISTS (SELECT FROM game.quest_runs WHERE run_id = '22222222-2222-4222-8222-222222222222'
                      AND quest_id = 17 AND character_id = 1 AND eligible AND version = 1 + rewarded
                      AND completed = (rewarded = 1) AND reward_index = 0 AND reward_id = 901 AND quantity = 3)
       OR (SELECT count(*) FROM economy.reward_claims JOIN game.mail USING (world_id, run_id, reward_index, mail_id)
           JOIN operations.receipts USING (world_id, operation_id, mail_id)
           WHERE operation_id = quest AND receiver_id = 1 AND reward_index = 0 AND reward_id = 901
             AND quantity = 3 AND NOT claimed) <> rewarded
    THEN RAISE EXCEPTION 'Unexpected inventory or quest state at %', phase; END IF;

    IF (SELECT count(*) FROM runtime.streams WHERE (stream_id, version) IN (('player/1',1+rewarded),('player/2',1))
        AND authority_region IS NULL) <> 2*sold
       OR (SELECT count(*) FROM runtime.events WHERE step = 0 AND (stream_id, version, operation_id, event_index)
           IN (('player/1',1,sale,0), ('player/2',1,sale,1), ('player/1',2,quest,0))) <> 2*sold + rewarded
       OR (SELECT count(*) FROM operations.outbox JOIN operations.receipts USING (world_id, operation_id, message_id)
           WHERE NOT delivered AND actor_id = 1 AND
               ((operation_id = sale AND kind = 'trade' AND recipient_id = 2 AND seller_coins = 130 AND buyer_coins = 170)
                OR (operation_id = quest AND kind = 'quest' AND recipient_id = 1))) <> sold + rewarded
    THEN RAISE EXCEPTION 'Unexpected progression or outbox at %', phase; END IF;

    -- DeliverAsync commits the inbox and notification together, then acknowledges
    -- in a second transaction. Use DeliverPendingAsync's exact ordering for ties.
    IF received = 1 AND NOT EXISTS (
        SELECT FROM (SELECT * FROM operations.outbox ORDER BY queued_at, message_id LIMIT 1) o
        JOIN operations.inbox USING (world_id, recipient_id, message_id)
        JOIN game.notifications n USING (world_id, message_id) WHERE n.character_id = o.recipient_id)
    THEN RAISE EXCEPTION 'Missing first committed delivery before acknowledgement'; END IF;

    PERFORM set_config('fouropen_lab.proof', encode(sha256(convert_to(proof::text, 'UTF8')), 'hex'), true);
END
$verify$;
SELECT current_setting('fouropen_lab.proof');
COMMIT;
