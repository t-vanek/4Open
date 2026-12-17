using System.Security.Cryptography;
using System.Text.Json;

namespace FourOpen.Game.Persistence;

public sealed partial class GameStore
{
    private static async Task RecordEffectAsync<T>(GameDbContext db, GameActor actor, Guid operation,
        long player, int index, T effect, CancellationToken token)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(effect);
        // Each progression stream advances atomically. Step zero denotes a transactional
        // command outside a map tick. Movement events carry the actual simulation step.
        await using var append = Sql(db, """
            WITH head AS (
                INSERT INTO runtime.streams (world_id, stream_id, version) VALUES (@world, @stream, 1)
                ON CONFLICT (world_id, stream_id) DO UPDATE SET version = runtime.streams.version + 1
                RETURNING world_id, stream_id, version
            )
            INSERT INTO runtime.events (world_id, stream_id, version, operation_id, event_index, schema_version,
                                        generation, step, occurred_at, payload, digest)
            SELECT world_id, stream_id, version, @operation, @idx, 1, @generation, 0,
                   clock_timestamp(), @payload, @hash FROM head
            """, ("world", actor.WorldId), ("stream", FormattableString.Invariant($"player/{player}")),
            ("operation", operation), ("idx", index), ("generation", actor.Generation),
            ("payload", payload), ("hash", SHA256.HashData(payload)));
        await append.ExecuteNonQueryAsync(token);
    }

    private static async Task QueueMessageAsync(GameDbContext db, Guid world, GameReceipt receipt,
        long recipient, CancellationToken token)
    {
        await using var command = Sql(db, """
            INSERT INTO operations.outbox (world_id, message_id, operation_id, recipient_id)
            VALUES (@world, @message, @operation, @recipient)
            """, ("world", world), ("message", receipt.MessageId),
            ("operation", receipt.OperationId), ("recipient", recipient));
        await command.ExecuteNonQueryAsync(token);
    }

    /// <summary>Resume after process loss without an in-memory list of messages. Return the
    /// number of acknowledgements won by this worker. Concurrent workers may see the same id.</summary>
    public async Task<int> DeliverPendingAsync(Guid worldId, int limit = 32, CancellationToken token = default)
    {
        if (limit is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(limit));
        var ids = new List<Guid>(limit);
        // Release the reader before attempting delivery, even with a one-connection pool.
        await using (var read = dataSource.CreateCommand("""
            SELECT message_id FROM operations.outbox
             WHERE world_id = @world AND NOT delivered
             ORDER BY queued_at, message_id LIMIT @limit
            """))
        {
            read.Parameters.AddWithValue("world", worldId);
            read.Parameters.AddWithValue("limit", limit);
            await using var rows = await read.ExecuteReaderAsync(token);
            while (await rows.ReadAsync(token)) ids.Add(rows.GetGuid(0));
        }
        int acknowledged = 0;
        foreach (var id in ids)
            if (await DeliverAsync(worldId, id, token)) acknowledged++;
        return acknowledged;
    }

    /// <summary>Local delivery from a committed outbox. The receiver records the message and
    /// its durable effect together. A lost acknowledgement permits redelivery, not a second effect.</summary>
    public async Task<bool> DeliverAsync(Guid worldId, Guid messageId, CancellationToken token = default)
    {
        bool pending = await TransactionAsync(async db =>
        {
            await using var receive = Sql(db, """
                WITH pending AS (
                    SELECT world_id, recipient_id, message_id FROM operations.outbox
                    WHERE world_id = @world AND message_id = @message AND NOT delivered
                ), received AS (
                    INSERT INTO operations.inbox (world_id, recipient_id, message_id)
                    SELECT * FROM pending ON CONFLICT DO NOTHING
                    RETURNING world_id, recipient_id, message_id
                ), notified AS (
                    INSERT INTO game.notifications (world_id, character_id, message_id) SELECT * FROM received
                )
                SELECT EXISTS (SELECT 1 FROM pending)
                """, ("world", worldId), ("message", messageId));
            return await receive.ExecuteScalarAsync(token) is true;
        }, token);
        if (!pending) return false;
        Probe?.Invoke(WriteStage.AfterDelivery);

        return await TransactionAsync(async db =>
        {
            await using var ack = Sql(db, """
                UPDATE operations.outbox SET delivered = true
                WHERE world_id = @world AND message_id = @message AND NOT delivered
                """, ("world", worldId), ("message", messageId));
            return await ack.ExecuteNonQueryAsync(token) == 1;
        }, token);
    }
}
