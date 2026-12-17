using FourOpen.Game.Recovery;
using FourOpen.Game.Runtime;
using Xunit;

namespace FourOpen.Game.Persistence.Tests;

public sealed class MovementJournalTests
{
    private static readonly RegionKey West = new(new EntitySpace(1, 0, GroupId: 1), "west");
    private static readonly RegionKey East = West with { Name = "east" };
    private static readonly EntityId Avatar = new(Guid.NewGuid());

    private static MovementStream Stream(Guid world, int boundary = 2) => new(world, 1, 1,
        new RegionArea(West, new(0, 0), new(boundary, 2)), new RegionArea(East, new(boundary, 0), new(4, 2)));

    private static MovementEvent Move(RegionRecovery live, float x)
    {
        long step = live.Sequence + 1;
        return live.PrepareMove(Guid.NewGuid(), new(1), Avatar, new(x, 2, 3), step, step * 2000,
            DateTimeOffset.UnixEpoch.AddMilliseconds(step).AddTicks(3)); // PostgreSQL timestamps are microseconds
    }

    private static async Task<MovementEvent> Append(GameLab lab, MovementStream stream, RegionRecovery live, float x)
    {
        var move = Move(live, x);
        var receipt = await lab.Store.CommitMoveAsync(lab.Actor, stream, move);
        Assert.Equal(move.Sequence, receipt.StreamVersion);
        Assert.True(live.Apply(move));
        return move;
    }

    [PostgresFact]
    public async Task BeforeCommitRollsBackHeadAndEventAndLostReplyDoesNotRepeatTheMove()
    {
        await using var lab = await GameLab.CreateAsync();
        var stream = Stream(lab.World);
        var move = Move(new RegionRecovery(stream), 63);
        await Assert.ThrowsAsync<IOException>(() =>
            lab.Failing(WriteStage.BeforeCommit).CommitMoveAsync(lab.Actor, stream, move));
        Assert.Null(await lab.Store.GetOperationAsync(lab.Actor, move.OperationId));
        Assert.Equal(0, (await lab.Store.RestoreRegionAsync(lab.Actor, stream)).Sequence);

        await Assert.ThrowsAsync<IOException>(() =>
            lab.Failing(WriteStage.AfterCommit).CommitMoveAsync(lab.Actor, stream, move));
        var receipt = await lab.Store.CommitMoveAsync(lab.Actor, stream, move);
        Assert.Equal(new GameReceipt(move.OperationId, Guid.Empty, StreamVersion: 1), receipt);
        Assert.Equal(receipt, await lab.Store.GetOperationAsync(lab.Actor, move.OperationId));
        await Assert.ThrowsAsync<GameRuleException>(() =>
            lab.Store.CommitMoveAsync(lab.Actor, stream, move with { Position = new(65, 2, 3) }));
        var restored = await lab.Store.RestoreRegionAsync(lab.Actor, stream);
        Assert.Equal(move.Position, restored.Find(move.Character)!.Position);
        Assert.Equal(1L, await lab.ReadAsync<long>("SELECT count(*) FROM runtime.events WHERE world_id=@world"));
        Assert.Equal(0L, await lab.ReadAsync<long>("SELECT count(*) FROM operations.outbox WHERE world_id=@world"));
    }

    [PostgresFact]
    public async Task InitialRestoreWaitsForAnUncommittedFirstEventInsteadOfReturningAnEmptyMap()
    {
        await using var lab = await GameLab.CreateAsync();
        var stream = Stream(lab.World);
        var move = Move(new RegionRecovery(stream), 63);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var resume = new ManualResetEventSlim();
        var prepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new GameStore(lab.Source)
        {
            Probe = stage =>
            {
                if (stage != WriteStage.BeforeCommit) return;
                prepared.SetResult();
                resume.Wait(limit.Token);
            }
        };
        var write = Task.Run(() => writer.CommitMoveAsync(lab.Actor, stream, move, limit.Token));
        Task<RegionRecovery> restore;
        try
        {
            if (await Task.WhenAny(prepared.Task, write).WaitAsync(limit.Token) == write) await write;
            restore = lab.Store.RestoreRegionAsync(lab.Actor, stream, limit.Token);
            // Observe an actual wait in the two-int advisory lock namespace. No timing
            // assumption about how quickly two clients reach the PostgreSQL server.
            while (!await lab.ReadAsync<bool>("""
                SELECT EXISTS(SELECT 1 FROM pg_locks WHERE locktype='advisory'
                    AND classid=hashtext(@world::text)::oid AND objsubid=2 AND NOT granted)
                """))
            {
                Assert.False(restore.IsCompleted);
                await Task.Delay(10, limit.Token);
            }
        }
        finally
        {
            resume.Set();
            await write;
        }
        Assert.Equal(1, (await restore).Sequence);
    }

    [PostgresFact]
    public async Task ConcurrentDistinctCommandsCannotBothAdvanceOneExpectedVersion()
    {
        await using var lab = await GameLab.CreateAsync();
        var stream = Stream(lab.World);
        var live = new RegionRecovery(stream);
        var attempts = new[] { Move(live, 63), Move(live, 64) };
        var results = await Task.WhenAll(attempts.Select(async move =>
        {
            try { return await lab.Store.CommitMoveAsync(lab.Actor, stream, move); }
            catch (GameRuleException) { return null; }
        }));
        var winner = Assert.Single(results.OfType<GameReceipt>());
        var confirmed = attempts.Single(m => m.OperationId == winner.OperationId);
        Assert.Equal(winner, await lab.Store.CommitMoveAsync(lab.Actor, stream, confirmed));
        Assert.True(live.Apply(confirmed));
        Assert.Equal(live.Snapshot(), (await lab.Store.RestoreRegionAsync(lab.Actor, stream)).Snapshot());
        Assert.Equal(1L, await lab.ReadAsync<long>("SELECT count(*) FROM operations.receipts WHERE world_id=@world"));
    }

    [PostgresFact]
    public async Task ASecondAuthorityOrSubstitutedLayoutCannotReuseTheSameLocalStream()
    {
        await using var lab = await GameLab.CreateAsync();
        var stream = Stream(lab.World);
        var live = new RegionRecovery(stream);
        var first = await Append(lab, stream, live, 63);
        var next = Move(live, 128);
        await Assert.ThrowsAsync<GameRuleException>(() =>
            lab.Store.CommitMoveAsync(lab.Actor, stream, next with { Character = new(2) }));
        await Assert.ThrowsAsync<GameRuleException>(() =>
            lab.Store.CommitMoveAsync(lab.Actor, stream, next with { Owner = West }));
        await Assert.ThrowsAsync<GameRuleException>(() =>
            lab.Store.CommitMoveAsync(lab.Actor, stream, next with { Entity = new(Guid.NewGuid()) }));
        await Assert.ThrowsAsync<GameRuleException>(() =>
            lab.Store.CommitMoveAsync(lab.Actor with { Generation = 2 }, stream, next));
        await Assert.ThrowsAsync<GameRuleException>(() =>
            lab.Store.RestoreRegionAsync(lab.Actor, Stream(Guid.NewGuid())));
        var altered = Stream(lab.World, boundary: 3);
        Assert.Equal(stream.StreamId, altered.StreamId);
        await Assert.ThrowsAsync<GameRuleException>(() => lab.Store.RestoreRegionAsync(lab.Actor, altered));
        await Assert.ThrowsAsync<GameRuleException>(() => lab.Store.CommitMoveAsync(lab.Actor, altered, first));
        await lab.ExecuteAsync("""
            INSERT INTO runtime.authority(world_id, region, owner_id, generation, active, valid_until)
                VALUES (@world, 'remote', 'elsewhere', 1, true, clock_timestamp() + interval '1 hour');
            UPDATE game.players SET region='remote' WHERE world_id=@world AND character_id=2
            """);
        var other = new GameActor(lab.World, 2, "remote", 1, "elsewhere");
        await Assert.ThrowsAsync<GameRuleException>(() => lab.Store.RestoreRegionAsync(other, stream));
        await Assert.ThrowsAsync<GameRuleException>(() => lab.Store.CheckpointAsync(other, stream));
        Assert.Equal(live.Snapshot(), (await lab.Store.RestoreRegionAsync(lab.Actor, stream)).Snapshot());
    }

    [PostgresFact]
    public async Task UnreadableOnlyCheckpointRequiresEveryEventFromTheBeginning()
    {
        await using var lab = await GameLab.CreateAsync();
        var stream = Stream(lab.World);
        var live = new RegionRecovery(stream);
        await Append(lab, stream, live, 63);
        await Append(lab, stream, live, 64);
        await lab.Store.CheckpointAsync(lab.Actor, stream);
        await Append(lab, stream, live, 128);

        // Matching SQL checksum, malformed application snapshot. The full journal
        // recovers the region, including its timer, only while version 1 exists.
        await lab.ExecuteAsync("""
            UPDATE runtime.snapshots SET payload=decode('bad0','hex'), digest=sha256(decode('bad0','hex'))
              WHERE world_id=@world AND stream_id LIKE 'movement/%' AND version=2
            """);
        Assert.Equal(live.Snapshot(), (await lab.Store.RestoreRegionAsync(lab.Actor, stream)).Snapshot());
        await lab.ExecuteAsync("""
            DELETE FROM runtime.events WHERE world_id=@world AND stream_id LIKE 'movement/%' AND version=1
            """);
        await Assert.ThrowsAsync<InvalidDataException>(() => lab.Store.RestoreRegionAsync(lab.Actor, stream));
        await Assert.ThrowsAsync<InvalidDataException>(() => lab.Store.CheckpointAsync(lab.Actor, stream));
    }

    [PostgresTheory]
    [InlineData(1970)]
    [InlineData(2026)]
    public async Task TimestampMustMatchTheExactStoredMicrosecondWithoutACheckpoint(int year)
    {
        await using var lab = await GameLab.CreateAsync();
        var stream = Stream(lab.World);
        var live = new RegionRecovery(stream);
        var move = Move(live, 63) with
        {
            OccurredAt = new DateTimeOffset(year, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(3)
        };
        await lab.Store.CommitMoveAsync(lab.Actor, stream, move);
        Assert.True(live.Apply(move));
        Assert.Equal(live.Snapshot(), (await lab.Store.RestoreRegionAsync(lab.Actor, stream)).Snapshot());

        // Both neighbouring microseconds are less than 10 ticks away from the raw
        // clock value. Only one is the encoded value, also before the PostgreSQL epoch.
        await lab.ExecuteAsync("""
            UPDATE runtime.events SET occurred_at = occurred_at +
                CASE WHEN occurred_at < timestamptz '2000-01-01 00:00:00+00'
                     THEN interval '-1 microsecond' ELSE interval '1 microsecond' END
              WHERE world_id=@world AND stream_id LIKE 'movement/%' AND version=1
            """);
        await Assert.ThrowsAsync<InvalidDataException>(() => lab.Store.RestoreRegionAsync(lab.Actor, stream));
    }

    [PostgresFact]
    public async Task DamagedNewestSnapshotRecoversFromOlderBaseEvenWhenItsCoveredEventWasArchived()
    {
        await using var lab = await GameLab.CreateAsync();
        var stream = Stream(lab.World);
        var live = new RegionRecovery(stream);
        await Append(lab, stream, live, 63);
        Assert.Equal(1, await lab.Store.CheckpointAsync(lab.Actor, stream));
        await Append(lab, stream, live, 64);
        Assert.Equal(2, await lab.Store.CheckpointAsync(lab.Actor, stream));
        await Append(lab, stream, live, 128);

        // Delete the first event so a blind replay from zero cannot accidentally pass.
        await lab.ExecuteAsync("""
            DELETE FROM runtime.events WHERE world_id=@world AND stream_id LIKE 'movement/%' AND version=1;
            UPDATE runtime.snapshots SET payload=decode('bad0','hex')
              WHERE world_id=@world AND stream_id LIKE 'movement/%' AND version=2
            """);
        var recovered = await lab.Store.RestoreRegionAsync(lab.Actor, stream);
        Assert.Equal(live.Snapshot(), recovered.Snapshot());
        Assert.Equal(East, recovered.Find(new(1))!.Owner);
        Assert.Equal(1, recovered.Population(East).Sequence);
    }

    [PostgresTheory]
    [InlineData("gap")]
    [InlineData("last")]
    [InlineData("digest")]
    [InlineData("metadata")]
    [InlineData("head")]
    public async Task BrokenHistoryCannotPublishAnOlderPositionOrBecomeANewCheckpoint(string damage)
    {
        await using var lab = await GameLab.CreateAsync();
        var stream = Stream(lab.World);
        var live = new RegionRecovery(stream);
        await Append(lab, stream, live, 63);
        await lab.Store.CheckpointAsync(lab.Actor, stream);
        await Append(lab, stream, live, 64);
        await Append(lab, stream, live, 128);
        await lab.ExecuteAsync(damage switch
        {
            "gap" => "DELETE FROM runtime.events WHERE world_id=@world AND stream_id LIKE 'movement/%' AND version=2",
            "last" => "DELETE FROM runtime.events WHERE world_id=@world AND stream_id LIKE 'movement/%' AND version=3",
            "digest" => "UPDATE runtime.events SET payload=decode('bad0','hex') WHERE world_id=@world AND stream_id LIKE 'movement/%' AND version=2",
            "metadata" => "UPDATE runtime.events SET step=step+1 WHERE world_id=@world AND stream_id LIKE 'movement/%' AND version=2",
            "head" => "UPDATE runtime.streams SET version=1 WHERE world_id=@world AND stream_id LIKE 'movement/%'",
            _ => throw new ArgumentOutOfRangeException(nameof(damage))
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => lab.Store.RestoreRegionAsync(lab.Actor, stream));
        await Assert.ThrowsAsync<InvalidDataException>(() => lab.Store.CheckpointAsync(lab.Actor, stream));
        Assert.Equal(1L, await lab.ReadAsync<long>("SELECT count(*) FROM runtime.snapshots WHERE world_id=@world"));
    }

    [PostgresFact]
    public async Task ReplayingOldPositionsDoesNotRewindTradeOrSendTheQuestRewardAgain()
    {
        await using var lab = await GameLab.CreateAsync();
        var stream = Stream(lab.World);
        var live = new RegionRecovery(stream);
        await Append(lab, stream, live, 63);
        await lab.Store.CheckpointAsync(lab.Actor, stream);
        await lab.Store.CommitTradeAsync(lab.Actor, new TradeCommand(Guid.NewGuid(), lab.Agreement, 2, 417, 2, 30, 1, 1));
        var receipt = await lab.Store.CompleteQuestAsync(lab.Actor, new QuestCommand(Guid.NewGuid(), lab.Run, 0, 1));
        await lab.Store.DeliverAsync(lab.World, receipt.MessageId);
        await Append(lab, stream, live, 128);
        for (int i = 0; i < 2; i++)
            Assert.Equal(live.Snapshot(), (await lab.Store.RestoreRegionAsync(lab.Actor, stream)).Snapshot());
        Assert.Equal(2L, await lab.ReadAsync<long>("SELECT owner_id FROM economy.items WHERE world_id=@world AND item_id=417"));
        Assert.Equal(130L, await lab.ReadAsync<long>("SELECT coins FROM game.players WHERE world_id=@world AND character_id=1"));
        Assert.Equal(1L, await lab.ReadAsync<long>("SELECT count(*) FROM game.mail WHERE world_id=@world"));
        Assert.Equal(1L, await lab.ReadAsync<long>("SELECT count(*) FROM game.notifications WHERE world_id=@world"));
        Assert.Equal(2L, await lab.ReadAsync<long>("SELECT count(*) FROM operations.outbox WHERE world_id=@world"));
    }
}
