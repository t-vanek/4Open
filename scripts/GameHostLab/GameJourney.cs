using System.Security.Cryptography;
using FourOpen.Game.Persistence;
using FourOpen.Game.Recovery;
using FourOpen.Game.Runtime;
using Npgsql;

namespace FourOpen.Game.Lab;

/// <summary>Disposable two-player fixture. Only host-a can enter, before it advertises
/// readiness. A partial journey is evidence of a failed run and must not be repaired here.</summary>
internal sealed class GameJourney
{
    private readonly RegionRecovery _state;
    private readonly RegionKey _west;
    private readonly RegionKey _east;

    private GameJourney(RegionRecovery state, RegionKey west, RegionKey east) =>
        (_state, _west, _east) = (state, west, east);

    public int ActivePlayers => _state.ActivePlayers(_west) + _state.ActivePlayers(_east);

    private static readonly GameActor Seller = new(LabPeers.WorldId, 1, "empty-a", 1, "host-a");
    private static readonly GameActor Buyer = Seller with { CharacterId = 2 };
    private static readonly EntityId Alice = new(new Guid("20000000-0000-4000-8000-000000000001"));
    private static readonly EntityId Bob = new(new Guid("20000000-0000-4000-8000-000000000002"));
    private static readonly TradeCommand Trade = new(Operation(5), new("11111111-1111-4111-8111-111111111111"),
        2, 417, 2, 30, 1, 1);
    private static readonly QuestCommand Quest = new(Operation(6), new("22222222-2222-4222-8222-222222222222"), 0, 1);
    private static readonly (GameActor Actor, MovementCommand Command)[] Moves =
    [
        (Seller, Move(1, Alice, 63, 1_000)), (Buyer, Move(2, Bob, 192, 2_000)),
        (Seller, Move(3, Alice, 128, 5_000)), (Buyer, Move(4, Bob, 64, 6_000))
    ];

    private static Guid Operation(byte number) => new(0x10000000, 0, 0x4000, 0x80, 0, 0, 0, 0, 0, 0, number);
    private static MovementCommand Move(byte step, EntityId entity, float x, long ms) =>
        new(Operation(step), entity, new(x, 0, 32), step, ms, DateTimeOffset.UnixEpoch.AddMilliseconds(ms));

    internal static async Task<GameJourney> OpenAsync(RegionLoop region, CancellationToken token)
    {
        var scope = new EntitySpace(1, 0, World: LabPeers.Scope.World, Environment: LabPeers.Scope.Environment);
        if (region.Key != new RegionKey(scope, Seller.Region, Seller.Generation))
            throw new InvalidDataException("Unexpected lab region.");
        var west = new RegionKey(scope, "west");
        var east = new RegionKey(scope, "east");
        var stream = new MovementStream(LabPeers.WorldId, 1, 1,
            new RegionArea(west, new(0, 0), new(2, 1)), new RegionArea(east, new(2, 0), new(4, 1)));
        var settings = new NpgsqlConnectionStringBuilder
        {
            Host = "/pg", Port = 5432, Database = "fouropen_lab", Username = "four_open_lab",
            Password = File.ReadAllText("/journey/password").Trim(), SslMode = SslMode.Disable
        };
        await using var source = NpgsqlDataSource.Create(settings.ConnectionString);
        var store = new GameStore(source);
        bool recovered = await CompletedAsync(source, token);
        byte[]? live = null;
        if (!recovered)
        {
            var writer = await MovementWriter.OpenAsync(store, region, Seller, stream, token);
            foreach (var (actor, command) in Moves)
            {
                var receipt = await writer.MoveAsync(actor, command, token);
                if (receipt.StreamVersion != command.Step)
                    throw new InvalidDataException("Unexpected movement sequence.");
                if (command.Step == 2 && await store.CheckpointAsync(Seller, stream, token) != 2)
                    throw new InvalidDataException("Missing intermediate checkpoint.");
            }
            live = await writer.SnapshotAsync(token);
            await store.CommitTradeAsync(Seller, Trade, token);
            await store.CompleteQuestAsync(Seller, Quest, token);
            if (await store.DeliverPendingAsync(LabPeers.WorldId, token: token) != 2 || !await CompletedAsync(source, token))
                throw new InvalidDataException("Incomplete delivery of lab effects.");
        }

        // All operations below are reads. Build the expected bytes independently in
        // memory, including the state at version 2, without resubmitting any command.
        var restored = await store.RestoreRegionAsync(Seller, stream, token);
        var expected = new RegionRecovery(stream);
        byte[] checkpoint = [];
        foreach (var (actor, move) in Moves)
        {
            var receipt = await store.GetOperationAsync(actor, move.OperationId, token);
            if (receipt != new GameReceipt(move.OperationId, Guid.Empty, StreamVersion: move.Step))
                throw new InvalidDataException("Missing movement receipt.");
            expected.Apply(expected.PrepareMove(move.OperationId, new((uint)actor.CharacterId),
                move.Entity, move.Position, move.Step, move.ElapsedMs, move.OccurredAt));
            if (move.Step == 2) checkpoint = expected.Snapshot();
        }
        byte[] actual = restored.Snapshot();
        var result = new GameJourney(restored, west, east);
        if (result.ActivePlayers != 2 || !actual.SequenceEqual(expected.Snapshot()) || live != null && !actual.SequenceEqual(live) ||
            restored.Find(new(1)) != new PlayerLocation(new(1), Alice, new(128, 0, 32), east) ||
            restored.Find(new(2)) != new PlayerLocation(new(2), Bob, new(64, 0, 32), west))
            throw new InvalidDataException("Unexpected recovered player state.");

        await VerifyEffectsAsync(source, store, stream, checkpoint, token);
        Console.WriteLine($"Journey {(recovered ? "recovered" : "committed")} {Convert.ToHexString(SHA256.HashData(actual))}");
        return result;
    }

    // Only the exact seed or the completed fixture can enter. The foreign keys tie
    // events and snapshots to streams, and messages and claims to receipts.
    private static async Task<bool> CompletedAsync(NpgsqlDataSource source, CancellationToken token)
    {
        await using var query = source.CreateCommand("""
            WITH state AS (
                SELECT count(*) AS receipts, count(*) = 6 AS done FROM operations.receipts WHERE world_id=@world
            )
            SELECT done FROM state WHERE receipts IN (0, 6)
              AND (SELECT count(*) FROM runtime.streams WHERE world_id=@world) = CASE WHEN done THEN 3 ELSE 0 END
              AND (SELECT count(*) FROM runtime.events WHERE world_id=@world) = CASE WHEN done THEN 7 ELSE 0 END
              AND (SELECT count(*)=2 AND bool_and(region='empty-a' AND capacity=8
                    AND inventory_version=CASE WHEN done THEN 2 ELSE 1 END
                    AND ((character_id=1 AND coins=CASE WHEN done THEN 130 ELSE 100 END)
                      OR (character_id=2 AND coins=CASE WHEN done THEN 170 ELSE 200 END)))
                   FROM game.players WHERE world_id=@world)
              AND (SELECT count(*)=1 AND bool_and(item_id=417 AND quantity=1
                    AND owner_id=CASE WHEN done THEN 2 ELSE 1 END
                    AND slot=CASE WHEN done THEN 2 ELSE 0 END
                    AND version=CASE WHEN done THEN 2 ELSE 1 END)
                   FROM economy.items WHERE world_id=@world)
              AND (SELECT count(*)=1 AND bool_and(agreement_id=@agreement AND consumed=done
                    AND seller_id=1 AND buyer_id=2 AND seller_approved AND buyer_approved
                    AND seller_version=1 AND buyer_version=1 AND item_id=417 AND item_version=1
                    AND target_slot=2 AND price=30) FROM economy.trade_agreements WHERE world_id=@world)
              AND (SELECT count(*)=1 AND bool_and(run_id=@run AND character_id=1 AND quest_id=17
                    AND version=CASE WHEN done THEN 2 ELSE 1 END AND eligible AND completed=done
                    AND reward_index=0 AND reward_id=901 AND quantity=3)
                   FROM game.quest_runs WHERE world_id=@world)
            """);
        query.Parameters.AddWithValue("world", LabPeers.WorldId);
        query.Parameters.AddWithValue("agreement", Trade.AgreementId);
        query.Parameters.AddWithValue("run", Quest.RunId);
        return await query.ExecuteScalarAsync(token) is bool complete ? complete
            : throw new InvalidDataException("Unexpected or partially committed lab journey.");
    }

    private static async Task VerifyEffectsAsync(NpgsqlDataSource source, GameStore store, MovementStream stream,
        byte[] checkpoint, CancellationToken token)
    {
        var sale = await store.GetOperationAsync(Seller, Trade.OperationId, token);
        var reward = await store.GetOperationAsync(Seller, Quest.OperationId, token);
        if (sale is not { SellerCoins: 130, BuyerCoins: 170 } || sale.MessageId == Guid.Empty ||
            reward is not { MailId: Guid mail } || mail == Guid.Empty || reward.MessageId == Guid.Empty ||
            reward.MessageId == sale.MessageId)
            throw new InvalidDataException("Missing trade or quest receipt.");
        await using var query = source.CreateCommand("""
            SELECT (SELECT count(*)=1 AND bool_and(stream_id=@stream AND version=2 AND generation=1 AND layout=1
                      AND payload=@checkpoint AND digest=sha256(payload)) FROM runtime.snapshots WHERE world_id=@world)
               AND (SELECT count(*)=1 AND bool_and(run_id=@run AND reward_index=0 AND operation_id=@quest AND mail_id=@mail)
                      FROM economy.reward_claims WHERE world_id=@world)
               AND (SELECT count(*)=1 AND bool_and(mail_id=@mail AND receiver_id=1 AND run_id=@run
                      AND reward_index=0 AND reward_id=901 AND quantity=3 AND NOT claimed)
                      FROM game.mail WHERE world_id=@world)
               AND (SELECT count(*) FROM operations.outbox WHERE world_id=@world)=2
               AND (SELECT count(*)=2 AND bool_and(o.delivered AND
                      ((o.operation_id=@trade AND o.message_id=@saleMessage AND o.recipient_id=2) OR
                       (o.operation_id=@quest AND o.message_id=@questMessage AND o.recipient_id=1)))
                      FROM operations.outbox o JOIN operations.inbox i USING(world_id,recipient_id,message_id)
                      JOIN game.notifications n ON n.world_id=o.world_id AND n.character_id=o.recipient_id
                                               AND n.message_id=o.message_id
                     WHERE o.world_id=@world)
            """);
        query.Parameters.AddWithValue("world", LabPeers.WorldId);
        query.Parameters.AddWithValue("stream", stream.StreamId);
        query.Parameters.AddWithValue("checkpoint", checkpoint);
        query.Parameters.AddWithValue("run", Quest.RunId);
        query.Parameters.AddWithValue("mail", mail);
        query.Parameters.AddWithValue("trade", Trade.OperationId);
        query.Parameters.AddWithValue("quest", Quest.OperationId);
        query.Parameters.AddWithValue("saleMessage", sale.MessageId);
        query.Parameters.AddWithValue("questMessage", reward.MessageId);
        if (await query.ExecuteScalarAsync(token) is not true)
            throw new InvalidDataException("Missing or inconsistent lab checkpoint, transfer or reward.");
    }
}
