using System.Security.Cryptography;
using FourOpen.Game.Recovery;

namespace FourOpen.Game.Persistence;

public sealed partial class GameStore
{
    /// <summary>Commit before applying to the live region. A lost reply can be retried with
    /// exactly the same event. The operation receipt and the new head are atomic.</summary>
    public Task<GameReceipt> CommitMoveAsync(GameActor actor, MovementStream stream, MovementEvent move,
        CancellationToken token = default) => TransactionAsync(async db =>
    {
        CheckMovementScope(actor, stream);
        if (actor.CharacterId != move.Character.Value || move.WorldId != stream.WorldId ||
            move.StreamId != stream.StreamId || move.Generation != stream.Generation ||
            move.LayoutVersion != stream.LayoutVersion)
            throw new GameRuleException("The move does not belong to this player or stream.");

        var payload = move.Encode();
        var digest = SHA256.HashData(payload);
        var prior = await BeginAsync(db, actor, move.OperationId, "move", digest, token);
        long head = await MovementHeadAsync(db, actor, stream, create: prior == null, token);
        if (prior != null)
        {
            if (prior.StreamVersion != move.Sequence || head < move.Sequence)
                throw new InvalidDataException("A movement receipt is ahead of the journal.");
            return prior;
        }
        if (move.ExpectedSequence != head) throw new GameRuleException("Stale movement sequence.");

        // The small P3 profile checks the event against a private, committed projection.
        // Never advance the caller's live state before the enclosing SQL commit succeeds.
        var projection = await ReplayAsync(db, stream, head, token);
        try
        {
            if (!projection.Apply(move)) throw new InvalidDataException("The move has no matching receipt.");
        }
        catch (InvalidDataException ex)
        {
            throw new GameRuleException(ex.Message);
        }

        await using var append = Sql(db, """
            INSERT INTO runtime.events
                (world_id, stream_id, version, operation_id, event_index, schema_version,
                 generation, step, occurred_at, payload, digest)
            VALUES (@world, @stream, @version, @operation, @index, @schema,
                    @generation, @step, @at, @payload, @digest)
            """, ("world", stream.WorldId), ("stream", stream.StreamId), ("version", move.Sequence),
            ("operation", move.OperationId), ("index", move.OperationIndex), ("schema", move.SchemaVersion),
            ("generation", move.Generation), ("step", move.Step), ("at", MovementTimestamp(move.OccurredAt)),
            ("payload", payload), ("digest", digest));
        await append.ExecuteNonQueryAsync(token);

        await using var advance = Sql(db, """
            UPDATE runtime.streams SET version = @next
            WHERE world_id = @world AND stream_id = @stream AND version = @expected
            """, ("next", move.Sequence), ("world", stream.WorldId), ("stream", stream.StreamId),
            ("expected", move.ExpectedSequence));
        if (await advance.ExecuteNonQueryAsync(token) != 1)
            throw new GameRuleException("Movement stream changed during append.");

        var receipt = new GameReceipt(move.OperationId, Guid.Empty, StreamVersion: move.Sequence);
        await SaveReceiptAsync(db, actor, "move", digest, receipt, token);
        return receipt;
    }, token);

    /// <summary>Build a verified checkpoint from durable state. The caller cannot supply a
    /// stale character snapshot or overwrite the shared inventory, coins or mail.</summary>
    public Task<long> CheckpointAsync(GameActor actor, MovementStream stream, CancellationToken token = default)
        => TransactionAsync(async db =>
    {
        CheckMovementScope(actor, stream);
        await RequireAuthorityAsync(db, actor, token);
        long head = await MovementHeadAsync(db, actor, stream, create: false, token);
        if (head == 0) throw new GameRuleException("There is no committed movement to checkpoint.");
        var projection = await ReplayAsync(db, stream, head, token);
        byte[] payload = projection.Snapshot();
        await using var save = Sql(db, """
            INSERT INTO runtime.snapshots (world_id, stream_id, version, generation, layout, payload, digest)
            VALUES (@world, @stream, @version, @generation, @layout, @payload, @digest)
            ON CONFLICT (world_id, stream_id, version) DO UPDATE
                SET generation = EXCLUDED.generation, layout = EXCLUDED.layout,
                    payload = EXCLUDED.payload, digest = EXCLUDED.digest
            """, ("world", stream.WorldId), ("stream", stream.StreamId), ("version", head),
            ("generation", stream.Generation), ("layout", stream.LayoutVersion),
            ("payload", payload), ("digest", SHA256.HashData(payload)));
        await save.ExecuteNonQueryAsync(token);
        return head;
    }, token);

    /// <summary>Only a complete projection may be published. An invalid suffix throws
    /// InvalidDataException and the owner must keep routing to this stream suspended.</summary>
    public Task<RegionRecovery> RestoreRegionAsync(GameActor actor, MovementStream stream,
        CancellationToken token = default) => TransactionAsync(async db =>
    {
        CheckMovementScope(actor, stream);
        await RequireAuthorityAsync(db, actor, token);
        long head = await MovementHeadAsync(db, actor, stream, create: false, token);
        return await ReplayAsync(db, stream, head, token);
    }, token);

    private static void CheckMovementScope(GameActor actor, MovementStream stream)
    {
        if (actor.WorldId != stream.WorldId || actor.Generation != stream.Generation)
            throw new GameRuleException("Movement authority belongs to another world or generation.");
    }

    // PostgreSQL stores whole microseconds from 2000-01-01. Use Npgsql's truncation
    // towards that epoch on both paths. The original 100 ns value stays in the payload.
    private static DateTime MovementTimestamp(DateTimeOffset time)
    {
        var epoch = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        long remainder = (time.UtcTicks - epoch.Ticks) % TimeSpan.TicksPerMicrosecond;
        return new DateTime(time.UtcTicks - remainder, DateTimeKind.Utc);
    }

    private static async Task<long> MovementHeadAsync(GameDbContext db, GameActor actor, MovementStream stream,
        bool create, CancellationToken token)
    {
        // A row lock cannot cover a stream that is being created. Reserve its name before
        // reading even an empty projection. PostgreSQL's two-int lock space is disjoint
        // from the single-bigint operation locks. A hash collision only serializes work.
        await using var reserve = Sql(db, """
            SELECT pg_advisory_xact_lock(hashtext(@world::text), hashtext(@stream))
            """, ("world", stream.WorldId), ("stream", stream.StreamId));
        await reserve.ExecuteNonQueryAsync(token);

        // Both local areas share a writer. Bind the first append to its authority and the
        // actual ordered rectangles, not just the caller's layout version number.
        var layout = SHA256.HashData(new RegionRecovery(stream).Snapshot());
        if (create)
        {
            await using var open = Sql(db, """
                INSERT INTO runtime.streams (world_id, stream_id, version, authority_region, layout_digest)
                VALUES (@world, @stream, 0, @region, @layout)
                ON CONFLICT (world_id, stream_id) DO NOTHING
                """, ("world", stream.WorldId), ("stream", stream.StreamId),
                ("region", actor.Region), ("layout", layout));
            await open.ExecuteNonQueryAsync(token);
        }

        // All append, recovery and checkpoint operations take this lock before reading
        // the events. A reader cannot observe an in-progress append or a changing head.
        await using var head = Sql(db, """
            SELECT s.version, s.authority_region = @region AND s.layout_digest = @layout,
                   EXISTS (SELECT 1 FROM runtime.events e
                           WHERE e.world_id = s.world_id AND e.stream_id = s.stream_id AND e.version > s.version)
                OR EXISTS (SELECT 1 FROM runtime.snapshots c
                           WHERE c.world_id = s.world_id AND c.stream_id = s.stream_id AND c.version > s.version)
            FROM runtime.streams s WHERE s.world_id = @world AND s.stream_id = @stream FOR UPDATE OF s
            """, ("region", actor.Region), ("layout", layout),
            ("world", stream.WorldId), ("stream", stream.StreamId));
        await using var row = await head.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token)) return 0;
        if (row.IsDBNull(1) || !row.GetBoolean(1))
            throw new GameRuleException("The requested authority or layout does not own this stream.");
        if (row.GetBoolean(2)) throw new InvalidDataException("Movement records exceed the confirmed stream head.");
        return row.GetInt64(0);
    }

    private static async Task<RegionRecovery> ReplayAsync(GameDbContext db, MovementStream stream,
        long head, CancellationToken token)
    {
        var state = await LoadCheckpointAsync(db, stream, head, token);
        if (state.Sequence == head) return state;

        // A missing event cannot be repaired by an older checkpoint: its required suffix
        // contains the same gap. The authoritative head, never MAX(events.version), is final.
        await using var read = Sql(db, """
            SELECT e.version, e.payload, e.digest, e.operation_id, e.event_index, e.schema_version,
                   e.generation, e.step, e.occurred_at, r.actor_id
              FROM runtime.events AS e
              JOIN operations.receipts AS r ON r.world_id = e.world_id AND r.operation_id = e.operation_id
                   AND r.kind = 'move' AND r.stream_version = e.version AND r.fingerprint = e.digest
             WHERE e.world_id = @world AND e.stream_id = @stream AND e.version > @from AND e.version <= @head
               AND e.occurred_at > timestamptz '0001-01-01 00:00:00+00'
               AND e.occurred_at < timestamptz '10000-01-01 00:00:00+00'
             ORDER BY e.version
            """, ("world", stream.WorldId), ("stream", stream.StreamId), ("from", state.Sequence), ("head", head));
        await using var rows = await read.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
        {
            var bytes = rows.GetFieldValue<byte[]>(1);
            if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(rows.GetFieldValue<byte[]>(2)))
                throw new InvalidDataException("Damaged movement payload.");
            var move = MovementEvent.Decode(bytes);
            if (move.Sequence != rows.GetInt64(0) || move.OperationId != rows.GetGuid(3) ||
                move.OperationIndex != rows.GetInt32(4) || move.SchemaVersion != rows.GetInt32(5) ||
                move.Generation != rows.GetInt64(6) || move.Step != rows.GetInt64(7) ||
                MovementTimestamp(move.OccurredAt) != rows.GetDateTime(8) ||
                move.Character.Value != rows.GetInt64(9) || !state.Apply(move))
                throw new InvalidDataException("Movement metadata does not match the confirmed operation.");
        }
        if (state.Sequence != head) throw new InvalidDataException("Movement history ends before its confirmed head.");
        return state;
    }

    private static async Task<RegionRecovery> LoadCheckpointAsync(GameDbContext db, MovementStream stream,
        long head, CancellationToken token)
    {
        await using var load = Sql(db, """
            SELECT version, payload, digest FROM runtime.snapshots
            WHERE world_id = @world AND stream_id = @stream AND version <= @head
              AND generation = @generation AND layout = @layout
            ORDER BY version DESC
            """, ("world", stream.WorldId), ("stream", stream.StreamId), ("head", head),
            ("generation", stream.Generation), ("layout", stream.LayoutVersion));
        await using var rows = await load.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
        {
            var bytes = rows.GetFieldValue<byte[]>(1);
            if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(rows.GetFieldValue<byte[]>(2))) continue;
            try { return RegionRecovery.Restore(stream, bytes, [], rows.GetInt64(0)); }
            catch (InvalidDataException) { /* Incomplete or incompatible. Try the preceding checkpoint. */ }
        }
        return new RegionRecovery(stream);
    }
}
