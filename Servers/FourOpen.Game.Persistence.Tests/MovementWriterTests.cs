using FourOpen.Game.Recovery;
using FourOpen.Game.Runtime;
using Xunit;

namespace FourOpen.Game.Persistence.Tests;

public sealed class MovementWriterTests
{
    private static readonly EntitySpace Map = new(1, 0, GroupId: 1);
    private static MovementStream Stream(Guid world) => new(world, 1, 1,
        new RegionArea(new(Map, "west"), new(0, 0), new(2, 1)),
        new RegionArea(new(Map, "east"), new(2, 0), new(4, 1)));

    private static MovementCommand Move(long step, float x) => new(Guid.NewGuid(), new(Guid.NewGuid()),
        new(x, 0, 32), step, step * 2_500, DateTimeOffset.UnixEpoch.AddMilliseconds(step * 2_500));

    [PostgresFact]
    public async Task DelayedFirstWriteBlocksTheStreamAndItsEntityWhileTheRegionClockAdvances()
    {
        await using var lab = await GameLab.CreateAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var resume = new ManualResetEventSlim();
        var prepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int delayNext = 0;
        var store = new GameStore(lab.Source)
        {
            Probe = stage =>
            {
                if (stage != WriteStage.BeforeCommit || Interlocked.Exchange(ref delayNext, 0) == 0) return;
                prepared.SetResult();
                resume.Wait(limit.Token);
            }
        };
        await using var runtime = new RegionRuntime(automaticTimers: false);
        var region = runtime.AddRegion(new(Map, lab.Actor.Region));
        var stream = Stream(lab.World);
        var writer = await MovementWriter.OpenAsync(store, region, lab.Actor, stream, limit.Token);
        var alice = Move(1, 63);
        var bob = Move(2, 128);
        var other = lab.Actor with { CharacterId = 2 };
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ticked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Volatile.Write(ref delayNext, 1);
        var first = writer.MoveAsync(lab.Actor, alice);
        Task<GameReceipt> second;
        try
        {
            if (await Task.WhenAny(prepared.Task, first).WaitAsync(limit.Token) == first) await first;
            second = writer.MoveAsync(other, bob);
            Assert.Equal(Admission.Accepted, region.TryPost(_ =>
            {
                disconnected.SetResult();
                return ValueTask.CompletedTask;
            }, resource: alice.Entity.Value, kind: RegionInput.Disconnect));
            using var timer = region.Schedule(TimeSpan.FromMilliseconds(100), _ =>
            {
                ticked.SetResult();
                return ValueTask.CompletedTask;
            });
            await Task.Delay(200, limit.Token);
            runtime.Pulse();
            await ticked.Task.WaitAsync(limit.Token);
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
            Assert.False(disconnected.Task.IsCompleted);
            Assert.Equal(1, region.Stats.Reservations);
            Assert.Equal(0L, await lab.ReadAsync<long>("SELECT count(*) FROM runtime.events WHERE world_id=@world"));
        }
        finally { resume.Set(); }

        var receipts = await Task.WhenAll(first, second).WaitAsync(limit.Token);
        Assert.Equal(1, receipts[0].StreamVersion);
        Assert.Equal(2, receipts[1].StreamVersion);
        await disconnected.Task.WaitAsync(limit.Token);
        var restored = await lab.Store.RestoreRegionAsync(lab.Actor, stream, limit.Token);
        Assert.Equal(2, restored.Sequence);
        Assert.Equal(alice.Position, restored.Find(new(1))!.Position);
        Assert.Equal(bob.Position, restored.Find(new(2))!.Position);
        Assert.Equal(restored.Snapshot(), await writer.SnapshotAsync(limit.Token));
    }

    [PostgresFact]
    public async Task LostCommitResponseUsesTheOriginalReceiptAndPublishesOnlyOnce()
    {
        await using var lab = await GameLab.CreateAsync();
        await using var runtime = new RegionRuntime();
        int commits = 0;
        var store = new GameStore(lab.Source)
        {
            Probe = stage =>
            {
                if (stage == WriteStage.AfterCommit && Interlocked.Increment(ref commits) == 2)
                    throw new IOException("Lost reply to the first move.");
            }
        };
        var stream = Stream(lab.World);
        var region = runtime.AddRegion(new(Map, lab.Actor.Region));
        var writer = await MovementWriter.OpenAsync(store, region, lab.Actor, stream);
        var command = Move(1, 63);
        var receipt = await writer.MoveAsync(lab.Actor, command);
        Assert.Equal(3, commits); // open, write, read-only reconciliation
        Assert.False(writer.IsSuspended);
        Assert.Equal(new GameReceipt(command.OperationId, Guid.Empty, StreamVersion: 1), receipt);
        Assert.Equal(receipt, await writer.MoveAsync(lab.Actor, command));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            writer.MoveAsync(lab.Actor, command with { Position = new(64, 0, 32) }));
        Assert.Equal(1L, await lab.ReadAsync<long>("SELECT count(*) FROM runtime.events WHERE world_id=@world"));
        Assert.Equal((await lab.Store.RestoreRegionAsync(lab.Actor, stream)).Snapshot(), await writer.SnapshotAsync());
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnconfirmedOutcomeSuspendsQueuedMovesUntilRecovery(bool committed)
    {
        await using var lab = await GameLab.CreateAsync();
        await using var runtime = new RegionRuntime();
        int armed = 0;
        var store = new GameStore(lab.Source)
        {
            Probe = stage =>
            {
                if (Volatile.Read(ref armed) == 0) return;
                // In the rollback case fail only once. A blind retry would now commit
                // a new event and the assertion below would catch it.
                if (!committed && stage == WriteStage.BeforeCommit && Interlocked.Exchange(ref armed, 0) == 1)
                    throw new IOException("The original transaction rolled back.");
                if (committed && stage == WriteStage.AfterCommit)
                    throw new IOException("Both the write and the lookup lost their replies.");
            }
        };
        var stream = Stream(lab.World);
        var region = runtime.AddRegion(new(Map, lab.Actor.Region));
        var writer = await MovementWriter.OpenAsync(store, region, lab.Actor, stream);
        var one = Move(1, 63);
        var two = Move(2, 128);
        var other = lab.Actor with { CharacterId = 2 };
        Volatile.Write(ref armed, 1);
        var first = writer.MoveAsync(lab.Actor, one);
        var second = writer.MoveAsync(other, two);
        await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        await Assert.ThrowsAsync<InvalidOperationException>(() => second);
        Assert.True(writer.IsSuspended);
        Assert.False(region.Faulted.IsCompleted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.SnapshotAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.MoveAsync(other, two));
        Assert.Null(await lab.Store.GetOperationAsync(other, two.OperationId));
        Assert.Equal(committed ? 1L : 0L,
            await lab.ReadAsync<long>("SELECT count(*) FROM runtime.events WHERE world_id=@world"));
        await runtime.StopAsync();

        await using var restarted = new RegionRuntime();
        var reopened = await MovementWriter.OpenAsync(lab.Store, restarted.AddRegion(region.Key), lab.Actor, stream);
        Assert.Equal(1, (await reopened.MoveAsync(lab.Actor, one)).StreamVersion);
        Assert.Equal(2, (await reopened.MoveAsync(other, two)).StreamVersion);
        Assert.Equal((await lab.Store.RestoreRegionAsync(lab.Actor, stream)).Snapshot(), await reopened.SnapshotAsync());
        Assert.Equal(2L, await lab.ReadAsync<long>("SELECT count(*) FROM runtime.events WHERE world_id=@world"));
    }
}
