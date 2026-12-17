using System.Security.Cryptography;
using System.Text.Json;
using FourOpen.Game.Modules;
using FourOpen.Game.Recovery;
using FourOpen.Game.Runtime;
using Xunit;

namespace FourOpen.Game.Persistence.Tests;

/// <summary>The runner starts a fresh test process after restarting PostgreSQL. Only the test
/// inputs, verifier key and expected hash cross this boundary outside the database.</summary>
public sealed class RestartTests
{
    private static readonly RegionKey West = new(new EntitySpace(1, 0, GroupId: 1), "west");
    private static readonly RegionKey East = West with { Name = "east" };
    private sealed record Proof(Guid World, byte[] Hash, byte[] Pin, SignedModule Plugin,
        TradeCommand Trade, QuestCommand Quest, Guid TradeMessage, DateTime StartedAt);

    private static MovementStream Stream(Guid world) => new(world, 1, 1,
        new RegionArea(West, new(0, 0), new(2, 1)), new RegionArea(East, new(2, 0), new(4, 1)));

    [PostgresFact]
    public async Task TwoPlayersSwapRegionsAndRecoverWithOneRewardAndOneTrade()
    {
        string path = Path.Combine(Environment.GetEnvironmentVariable("FOUROPEN_TEST_PROOF")!, "expected.json");
        if (Environment.GetEnvironmentVariable("FOUROPEN_TEST_PHASE") == "restart")
        {
            await VerifyRestart(JsonSerializer.Deserialize<Proof>(await File.ReadAllBytesAsync(path))!);
            return;
        }

        await using var lab = await GameLab.CreateAsync();
        var started = await lab.ReadAsync<DateTime>("SELECT pg_postmaster_start_time()");
        var stream = Stream(lab.World);
        var live = new RegionRecovery(stream);
        await using var host = new RegionRuntime(automaticTimers: false);
        var writer = host.AddRegion(new RegionKey(East.Scope, lab.Actor.Region));
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pin = key.ExportSubjectPublicKeyInfo();
        var dll = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "FourOpen.Game.PopulationReporter.dll"));
        var manifest = ModuleManifest.ForReporter(dll).Serialize();
        byte[] Sign(byte[] data) => key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        var plugin = new SignedModule(manifest, Convert.ToHexString(SHA256.HashData(manifest)), Sign(manifest), dll, Sign(dll));
        using var module = new ModuleHost(trustedPublicKey: pin);
        module.RegisterStatic(new PopulationReporter());
        var alice = new EntityId(Guid.NewGuid());
        var bob = new EntityId(Guid.NewGuid());

        async Task<GameReceipt> Dispatch(EntityId entity,
            Func<RegionTurn, Action<RegionTurn, IoResult<GameReceipt>>, Admission> start)
        {
            var accepted = new TaskCompletionSource<GameReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.Equal(Admission.Accepted, await writer.PostAsync(turn =>
            {
                Assert.Equal(Admission.Accepted, start(turn, (completion, reply) =>
                {
                    Assert.Equal(RegionInput.Completion, completion.Kind);
                    if (reply.Error != null) accepted.SetException(reply.Error);
                    else accepted.SetResult(reply.Value!);
                }));
                return ValueTask.CompletedTask;
            }, resource: entity.Value, kind: RegionInput.Durable));
            var completed = await Task.WhenAny(accepted.Task, writer.Faulted).WaitAsync(TimeSpan.FromSeconds(15));
            if (completed == writer.Faulted) throw await writer.Faulted;
            return await accepted.Task;
        }

        Task<GameReceipt> Move(uint id, EntityId entity, float x, long ms) => Dispatch(entity, (turn, finish) =>
        {
            var actor = lab.Actor with { CharacterId = id };
            var move = live.PrepareMove(Guid.NewGuid(), new(id), entity, new(x, 0, 32),
                live.Step + 1, ms, DateTimeOffset.UnixEpoch.AddMilliseconds(ms), x >= 128 ? module.ActiveVersion : null);
            return turn.TryStartIo(entity.Value, 128, () => lab.Store.CommitMoveAsync(actor, stream, move),
                (completion, reply) =>
                {
                    if (reply.Error == null)
                    {
                        Assert.Equal(move.Sequence, reply.Value!.StreamVersion);
                        Assert.True(live.Apply(move));
                        if (ms == 5_000)
                        {
                            Assert.Equal(new PopulationCommand(1, 2), module.CloseStep(ms, live.ActivePlayers(East)));
                            Assert.Null(module.CloseStep(ms, live.ActivePlayers(East)));
                        }
                    }
                    finish(completion, reply);
                });
        });

        await Move(1, alice, 63, 1_000);
        await Move(2, bob, 192, 2_000);
        Assert.Equal(2, await lab.Store.CheckpointAsync(lab.Actor, stream));
        Assert.Equal(ModuleChange.Applied, module.Replace(plugin));
        await Move(1, alice, 128, 5_000);
        await Move(2, bob, 64, 6_000);

        var trade = new TradeCommand(Guid.NewGuid(), lab.Agreement, 2, 417, 2, 30, 1, 1);
        var quest = new QuestCommand(Guid.NewGuid(), lab.Run, 0, 1);
        var seller = lab.Actor;
        var sale = await Dispatch(alice, (turn, finish) => turn.TryStartIo(alice.Value, 128,
            () => lab.Store.CommitTradeAsync(seller, trade), finish, alias: bob.Value));
        await Assert.ThrowsAsync<IOException>(() =>
            lab.Failing(WriteStage.AfterDelivery).DeliverAsync(lab.World, sale.MessageId));
        var lostReply = lab.Failing(WriteStage.AfterCommit);
        await Assert.ThrowsAsync<IOException>(() => Dispatch(alice, (turn, finish) => turn.TryStartIo(alice.Value,
            128, () => lostReply.CompleteQuestAsync(seller, quest), finish)));
        await host.StopAsync();
        await File.WriteAllBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(
            new Proof(lab.World, SHA256.HashData(live.Snapshot()), pin, plugin, trade, quest, sale.MessageId, started)));
    }

    private static async Task VerifyRestart(Proof proof)
    {
        await using var lab = GameLab.Reopen(proof.World);
        Assert.NotEqual(proof.StartedAt, await lab.ReadAsync<DateTime>("SELECT pg_postmaster_start_time()"));
        var restored = await lab.Store.RestoreRegionAsync(lab.Actor, Stream(lab.World));
        Assert.Equal(4, restored.Sequence);
        Assert.Equal(proof.Hash, SHA256.HashData(restored.Snapshot()));
        Assert.Equal((128f, East), (restored.Find(new(1))!.Position.X, restored.Find(new(1))!.Owner));
        Assert.Equal((64f, West), (restored.Find(new(2))!.Position.X, restored.Find(new(2))!.Owner));
        using var report = restored.Population(East).Resume(proof.Pin, proof.Plugin);
        Assert.Equal((2, 1, 1), (report.ActiveVersion, report.TimerCount, report.SubscriptionCount));
        Assert.Null(report.CloseStep(9_999, restored.ActivePlayers(East)));
        Assert.Equal(new PopulationCommand(2, 1), report.CloseStep(10_000, restored.ActivePlayers(East)));

        // Check the committed recipient state *before* redelivery can conceal a lost write.
        Assert.Equal(proof.TradeMessage, await lab.ReadAsync<Guid>("""
            SELECT o.message_id FROM operations.outbox o
              JOIN operations.inbox i USING (world_id, recipient_id, message_id)
              JOIN game.notifications n USING (world_id, message_id)
             WHERE o.world_id=@world AND o.recipient_id=2 AND n.character_id=2 AND NOT o.delivered
            """));
        Assert.Equal(1L, await lab.ReadAsync<long>("SELECT count(*) FROM game.notifications WHERE world_id=@world"));
        Assert.Equal(1L, await lab.ReadAsync<long>("SELECT count(*) FROM game.mail WHERE world_id=@world"));
        var quest = await lab.Store.GetOperationAsync(lab.Actor, proof.Quest.OperationId);
        Assert.NotNull(quest);
        Assert.Equal(quest, await lab.Store.CompleteQuestAsync(lab.Actor, proof.Quest));
        Assert.Equal(proof.TradeMessage, (await lab.Store.CommitTradeAsync(lab.Actor, proof.Trade)).MessageId);
        Assert.Equal(2, await lab.Store.DeliverPendingAsync(lab.World));
        Assert.Equal(0, await lab.Store.DeliverPendingAsync(lab.World));
        Assert.False(await lab.Store.DeliverAsync(lab.World, proof.TradeMessage));
        Assert.Equal(2L, await lab.ReadAsync<long>("SELECT count(*) FROM game.notifications WHERE world_id=@world"));
        Assert.Equal(quest.MessageId, await lab.ReadAsync<Guid>(
            "SELECT message_id FROM game.notifications WHERE world_id=@world AND character_id=1"));
        Assert.Equal(1L, await lab.ReadAsync<long>("SELECT count(*) FROM game.mail WHERE world_id=@world"));
        Assert.Equal(2L, await lab.ReadAsync<long>("SELECT owner_id FROM economy.items WHERE world_id=@world AND item_id=417"));
        Assert.Equal(130L, await lab.ReadAsync<long>("SELECT coins FROM game.players WHERE world_id=@world AND character_id=1"));
        Assert.Equal(170L, await lab.ReadAsync<long>("SELECT coins FROM game.players WHERE world_id=@world AND character_id=2"));
    }
}
