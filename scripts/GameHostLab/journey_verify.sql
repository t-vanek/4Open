-- Run with psql -XAt before and after the host restart. Compare the single result line.
\set ON_ERROR_STOP on
\set QUIET on
BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL search_path = pg_catalog;
SET LOCAL TIME ZONE 'UTC';
SET LOCAL DateStyle = 'ISO, YMD';
SET LOCAL bytea_output = 'hex';

DO $verify$
DECLARE
    lab_world constant uuid := '5e5bbf72-7640-4281-a7bf-e737957d724d';
    agreement constant uuid := '11111111-1111-4111-8111-111111111111';
    quest_run constant uuid := '22222222-2222-4222-8222-222222222222';
    sale constant uuid := '10000000-0000-4000-8000-000000000005';
    quest constant uuid := '10000000-0000-4000-8000-000000000006';
    movement constant text := 'movement/' || upper(encode(sha256(convert_to(
        format('["%s","lab","europe",0,1,0,0]', lab_world), 'UTF8')), 'hex'));
    scope constant jsonb := '{"Channel":1,"MapId":0,"InstanceId":0,"GroupId":0,"World":"europe","Environment":"lab"}';
    west constant jsonb := jsonb_build_object('Scope', scope, 'Name', 'west', 'Generation', 1);
    east constant jsonb := jsonb_build_object('Scope', scope, 'Name', 'east', 'Generation', 1);
    reporter constant jsonb := '{"State":{"Version":1,"LastActivePlayers":null},"Sequence":0,"NextDueMs":5000}';
    common constant jsonb := jsonb_build_object('WorldId', lab_world, 'StreamId', movement,
        'SchemaVersion', 1, 'Generation', 1, 'LayoutVersion', 1);
    relation text;
    expected integer;
    contents jsonb;
    proof jsonb := '{}';
    input record;
    operation uuid;
    moment timestamptz;
    envelope json;
    body json;
    location jsonb;
    players jsonb := '[]';
    receipts jsonb := '[]';
    reward_mail uuid;
BEGIN
    IF current_database() <> 'fouropen_lab' THEN RAISE EXCEPTION 'Expected fouropen_lab'; END IF;

    -- Include every durable value and its creating transaction, even for an UPDATE
    -- that changed no values. Row locks can change xmax without rewriting a row.
    FOR relation, expected IN VALUES
        ('operations.schema_versions', 1), ('identity.worlds', 1), ('runtime.authority', 1),
        ('game.players', 2), ('economy.items', 1), ('economy.trade_agreements', 1),
        ('game.quest_runs', 1), ('economy.reward_claims', 1), ('game.mail', 1),
        ('runtime.streams', 3), ('runtime.events', 7), ('runtime.snapshots', 1),
        ('operations.receipts', 6), ('operations.outbox', 2), ('operations.inbox', 2), ('game.notifications', 2)
    LOOP
        EXECUTE format('SELECT jsonb_agg(jsonb_build_array(t.xmin::text, to_jsonb(t))
                            ORDER BY to_jsonb(t)::text COLLATE "C") FROM %s AS t', relation::regclass)
           INTO contents;
        IF jsonb_array_length(contents) IS DISTINCT FROM expected THEN
            RAISE EXCEPTION 'Unexpected row count in % (expected %)', relation, expected;
        END IF;
        proof := proof || jsonb_build_object(relation, contents);
    END LOOP;

    IF (SELECT version FROM operations.schema_versions) <> 1
       OR NOT EXISTS (SELECT FROM runtime.authority WHERE world_id = lab_world AND region = 'empty-a'
                      AND owner_id = 'host-a' AND generation = 1 AND active AND valid_until > clock_timestamp())
       OR NOT EXISTS (SELECT FROM runtime.streams WHERE stream_id = movement AND version = 4
                      AND authority_region = 'empty-a' AND layout_digest IS NOT NULL)
       OR (SELECT count(*) FROM runtime.streams WHERE (stream_id, version) IN (('player/1', 2), ('player/2', 1))
           AND authority_region IS NULL) <> 2
       OR EXISTS (SELECT FROM runtime.events WHERE generation <> 1 OR schema_version <> 1 OR sha256(payload) <> digest)
       OR EXISTS (SELECT FROM operations.receipts WHERE kind <> 'trade'
                  AND (seller_coins IS NOT NULL OR buyer_coins IS NOT NULL))
    THEN RAISE EXCEPTION 'Incorrect authority, stream heads or event integrity'; END IF;

    -- All four moves, including those covered by the checkpoint, need their own
    -- receipt, checksum and expected placement. The players finish on opposite sides.
    FOR input IN SELECT * FROM (VALUES (1, 1, 63, 1000, 'west'), (2, 2, 192, 2000, 'east'),
                                       (3, 1, 128, 5000, 'east'), (4, 2, 64, 6000, 'west'))
                                AS expected_moves(seq, player, x, ms, area)
    LOOP
        operation := ('10000000-0000-4000-8000-00000000000' || input.seq)::uuid;
        moment := timestamptz 'epoch' + input.ms * interval '1 millisecond';
        SELECT convert_from(e.payload, 'UTF8')::json INTO STRICT envelope
          FROM runtime.events e JOIN operations.receipts r USING (world_id, operation_id)
         WHERE e.stream_id = movement AND e.version = input.seq AND e.operation_id = operation
           AND e.event_index = 0 AND e.step = input.seq AND e.occurred_at = moment
           AND r.kind = 'move' AND r.stream_version = e.version AND r.actor_id = input.player AND r.fingerprint = e.digest;
        body := envelope->'Data';
        location := jsonb_build_object('Character', jsonb_build_object('Value', input.player),
            'Entity', jsonb_build_object('Value', '20000000-0000-4000-8000-00000000000' || input.player),
            'Position', jsonb_build_object('X', input.x, 'Y', 0, 'Z', 32),
            'Owner', CASE input.area WHEN 'east' THEN east ELSE west END);
        IF envelope->>'Sha256' IS DISTINCT FROM upper(encode(sha256(convert_to(body::text, 'UTF8')), 'hex'))
           OR (body->>'OccurredAt')::timestamptz IS DISTINCT FROM moment
           OR body::jsonb - 'OccurredAt' IS DISTINCT FROM common || location || jsonb_build_object(
               'ExpectedSequence', input.seq - 1, 'Sequence', input.seq, 'OperationId', operation,
               'OperationIndex', 0, 'Step', input.seq, 'ElapsedMs', input.ms, 'ReporterVersion', 1)
        THEN RAISE EXCEPTION 'Invalid movement at step %', input.seq; END IF;
        IF input.seq <= 2 THEN
            players := players || location;
            receipts := receipts || jsonb_build_object('OperationId', operation, 'Sequence', input.seq,
                'RegionName', input.area, 'ReporterVersion', 1, 'Fingerprint', envelope->>'Sha256');
        END IF;
    END LOOP;

    SELECT convert_from(payload, 'UTF8')::json INTO STRICT envelope FROM runtime.snapshots
     WHERE stream_id = movement AND version = 2 AND generation = 1 AND layout = 1 AND sha256(payload) = digest;
    body := envelope->'Data';
    IF envelope->>'Sha256' IS DISTINCT FROM upper(encode(sha256(convert_to(body::text, 'UTF8')), 'hex'))
       OR body::jsonb IS DISTINCT FROM common || jsonb_build_object(
           'Sequence', 2, 'Step', 2, 'ElapsedMs', 2000, 'Players', players, 'Receipts', receipts,
           'Areas', jsonb_build_array(
               jsonb_build_object('Key', east, 'Begin', '{"X":2,"Z":0}'::jsonb, 'End', '{"X":4,"Z":1}'::jsonb),
               jsonb_build_object('Key', west, 'Begin', '{"X":0,"Z":0}'::jsonb, 'End', '{"X":2,"Z":1}'::jsonb)),
           'Reporters', jsonb_build_array(reporter || jsonb_build_object('Owner', east),
                                          reporter || jsonb_build_object('Owner', west)))
    THEN RAISE EXCEPTION 'Incorrect movement checkpoint'; END IF;

    IF (SELECT count(*) FROM game.players WHERE region = 'empty-a' AND inventory_version = 2 AND capacity = 8
        AND (character_id, coins) IN ((1, 130), (2, 170))) <> 2
       OR NOT EXISTS (SELECT FROM economy.items WHERE item_id = 417 AND owner_id = 2 AND slot = 2
                      AND quantity = 1 AND version = 2)
       OR NOT EXISTS (SELECT FROM economy.trade_agreements WHERE agreement_id = agreement AND consumed
                      AND seller_id = 1 AND buyer_id = 2 AND seller_approved AND buyer_approved
                      AND seller_version = 1 AND buyer_version = 1 AND item_id = 417 AND item_version = 1
                      AND price = 30 AND target_slot = 2)
       OR NOT EXISTS (SELECT FROM operations.receipts WHERE operation_id = sale AND kind = 'trade'
                      AND actor_id = 1 AND seller_coins = 130 AND buyer_coins = 170
                      AND fingerprint = sha256(convert_to(format(
                          '{"OperationId":"%s","AgreementId":"%s","BuyerId":2,"ItemId":417,'
                          '"TargetSlot":2,"Price":30,"SellerVersion":1,"BuyerVersion":1}', sale, agreement), 'UTF8')))
       OR (SELECT count(*) FROM runtime.events WHERE operation_id = sale AND step = 0
           AND (stream_id, version, event_index) IN (('player/1', 1, 0), ('player/2', 1, 1))
           AND convert_from(payload, 'UTF8')::jsonb = jsonb_build_object('Type', 'trade.committed',
               'AgreementId', agreement, 'SellerId', 1, 'BuyerId', 2, 'ItemId', 417, 'TargetSlot', 2, 'Price', 30,
               'SellerCoins', 130, 'BuyerCoins', 170, 'SellerVersion', 2, 'BuyerVersion', 2, 'ItemVersion', 2)) <> 2
    THEN RAISE EXCEPTION 'Trade, balances or inventories do not match'; END IF;

    SELECT m.mail_id INTO STRICT reward_mail
      FROM game.quest_runs q JOIN economy.reward_claims c USING (world_id, run_id, reward_index)
      JOIN game.mail m USING (world_id, run_id, reward_index, mail_id)
      JOIN operations.receipts r USING (world_id, operation_id, mail_id)
     WHERE q.run_id = quest_run AND q.character_id = 1 AND q.quest_id = 17 AND q.version = 2 AND q.eligible
       AND q.completed AND q.reward_index = 0 AND q.reward_id = 901 AND q.quantity = 3
       AND m.receiver_id = 1 AND m.reward_id = 901 AND m.quantity = 3 AND NOT m.claimed
       AND r.operation_id = quest AND r.actor_id = 1 AND r.kind = 'quest'
       AND r.mail_id <> '00000000-0000-0000-0000-000000000000'
       AND r.fingerprint = sha256(convert_to(format(
           '{"OperationId":"%s","RunId":"%s","RewardIndex":0,"ExpectedVersion":1}', quest, quest_run), 'UTF8'));
    IF NOT EXISTS (SELECT FROM runtime.events WHERE operation_id = quest AND step = 0
                   AND stream_id = 'player/1' AND version = 2 AND event_index = 0
                   AND convert_from(payload, 'UTF8')::jsonb = jsonb_build_object('Type', 'quest.completed',
                       'RunId', quest_run, 'QuestId', 17, 'Version', 2, 'RewardIndex', 0,
                       'RewardId', 901, 'Quantity', 3, 'MailId', reward_mail))
    THEN RAISE EXCEPTION 'Quest event does not match the awarded mail'; END IF;

    IF (SELECT count(*) FROM operations.outbox o
        JOIN operations.inbox USING (world_id, recipient_id, message_id)
        JOIN game.notifications n USING (world_id, message_id)
        JOIN operations.receipts r USING (world_id, operation_id, message_id)
        WHERE o.delivered AND n.character_id = o.recipient_id
          AND o.message_id <> '00000000-0000-0000-0000-000000000000'
          AND (o.operation_id, o.recipient_id) IN ((sale, 2), (quest, 1))) <> 2
    THEN RAISE EXCEPTION 'Expected exactly one notification per recipient'; END IF;

    PERFORM set_config('fouropen_lab.journey', encode(sha256(convert_to(proof::text, 'UTF8')), 'hex'), true);
END
$verify$;
SELECT current_setting('fouropen_lab.journey');
COMMIT;
