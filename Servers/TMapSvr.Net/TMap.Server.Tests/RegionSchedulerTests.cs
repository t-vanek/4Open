using System.Collections.Concurrent;
using FourOpen.Game;
using FourOpen.Game.Runtime;
using Xunit;

namespace TMap.Server.Tests;

public class RegionSchedulerTests
{
    // Wall time guards a stuck test only. All scheduling decisions use ManualRegionTime.
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly RegionKey Map = new(new EntitySpace(1, 2), "map", 7);
    private static readonly RegionKey Neighbour = new(new EntitySpace(1, 3), "neighbour");

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    public async Task PacketAndPulseAtTheSameDeadlineKeepAdmissionOrderAcrossLegacyWrap(int workers, bool packetFirst)
    {
        var clock = new ManualRegionTime();
        await using var runtime = new RegionRuntime(new RegionLimits { Workers = workers }, clock, automaticTimers: false);
        var region = runtime.AddRegion(Map);
        foreach (long deadlineMs in new[] { 1_000L, (long)uint.MaxValue + 1 })
        {
            var before = Signal();
            var turns = new List<RegionTurn>();
            ValueTask Record(RegionTurn turn)
            {
                turns.Add(turn);
                return ValueTask.CompletedTask;
            }

            var due = TimeSpan.FromMilliseconds(deadlineMs);
            clock.Advance(due - TimeSpan.FromSeconds(1) - runtime.Now);
            using var timer = region.Schedule(TimeSpan.FromSeconds(1), Record);
            clock.Advance(TimeSpan.FromMilliseconds(999));
            runtime.Pulse();
            Assert.Equal(Admission.Accepted, region.TryPost(turn =>
            {
                turns.Add(turn);
                before.SetResult();
                return ValueTask.CompletedTask;
            }, generation: Map.Generation));
            await before.Task.WaitAsync(Watchdog);
            Assert.Equal(due - TimeSpan.FromMilliseconds(1), Assert.Single(turns).Now);

            clock.Advance(TimeSpan.FromMilliseconds(1));
            if (!packetFirst) runtime.Pulse();
            Assert.Equal(Admission.Accepted, region.TryPost(Record));
            runtime.Pulse();
            var drained = Signal();
            Assert.Equal(Admission.Accepted, region.TryPost(_ =>
            {
                drained.SetResult();
                return ValueTask.CompletedTask;
            }));
            await drained.Task.WaitAsync(Watchdog);

            Assert.Equal(3, turns.Count);
            Assert.All(turns, t => Assert.Equal(Map, t.Region));
            Assert.True(turns[0].Sequence < turns[1].Sequence && turns[1].Sequence < turns[2].Sequence);
            Assert.Equal(RegionInput.Command, turns[0].Kind);
            var tick = turns[packetFirst ? 2 : 1];
            var packet = turns[packetFirst ? 1 : 2];
            Assert.Equal(RegionInput.Timer, tick.Kind);
            Assert.Equal(due, tick.Due);
            Assert.Equal(due, tick.Now);
            Assert.Equal(RegionInput.Command, packet.Kind);
            Assert.Null(packet.Due);
            Assert.Equal(due, packet.AcceptedAt);
            Assert.Equal(due, packet.Now);
        }
        Assert.Equal(1, region.Stats.PeakConcurrency);
    }

    [Fact]
    public async Task StopAdmitsAlreadyDueTimersInDeadlineOrderAndSkipsCancelledQueuedWork()
    {
        var clock = new ManualRegionTime();
        await using var runtime = new RegionRuntime(new RegionLimits(), clock, automaticTimers: false);
        var region = runtime.AddRegion(Map);
        var release = Signal();
        var entered = Signal();
        var events = new List<string>();
        IDisposable At(int ms, string name) => region.Schedule(TimeSpan.FromMilliseconds(ms), _ =>
        {
            events.Add(name);
            return ValueTask.CompletedTask;
        });

        using var last = At(300, "last");
        using var first = At(200, "first");
        using var tied = At(200, "second");
        using var cancelled = At(100, "cancelled");
        using var future = At(301, "future");
        try
        {
            Assert.Equal(Admission.Accepted, region.TryPost(async _ =>
            {
                entered.SetResult();
                await release.Task.WaitAsync(Watchdog);
            }));
            await entered.Task.WaitAsync(Watchdog);
            clock.Advance(TimeSpan.FromMilliseconds(100));
            runtime.Pulse();
            cancelled.Dispose();
            clock.Advance(TimeSpan.FromMilliseconds(200));
            // Deliberately omit the next pulse. Shutdown must catch the three due timers.
            Assert.False(runtime.StopAsync().IsCompleted);
        }
        finally { release.TrySetResult(); }
        await runtime.StopAsync().WaitAsync(Watchdog);
        Assert.Equal(new[] { "first", "second", "last" }, events);
        Assert.Equal(0, region.Stats.Timers);
    }

    [Fact]
    public async Task CalendarJumpsDoNotFireMonotonicTimersOrMultiplyLateTicks()
    {
        var clock = new ManualRegionTime();
        await using var runtime = new RegionRuntime(new RegionLimits { MaxTimers = 1 }, clock, automaticTimers: false);
        var region = runtime.AddRegion(Map);
        var turns = new List<RegionTurn>();
        ValueTask Record(RegionTurn turn)
        {
            turns.Add(turn);
            return ValueTask.CompletedTask;
        }
        async Task PulseAndDrain()
        {
            runtime.Pulse();
            runtime.Pulse();
            var drained = Signal();
            Assert.Equal(Admission.Accepted, region.TryPost(_ =>
            {
                drained.SetResult();
                return ValueTask.CompletedTask;
            }));
            await drained.Task.WaitAsync(Watchdog);
        }

        var second = TimeSpan.FromSeconds(1);
        var cancelled = region.Schedule(second, Record);
        Assert.Throws<InvalidOperationException>(() => region.Schedule(second, Record));
        cancelled.Dispose();
        cancelled.Dispose();
        using var periodic = region.Schedule(second, Record, second);
        clock.ShiftUtc(TimeSpan.FromDays(2));
        await PulseAndDrain();
        Assert.Empty(turns);

        clock.ShiftUtc(TimeSpan.FromDays(-3));
        clock.Advance(9 * second);
        await PulseAndDrain();
        var late = Assert.Single(turns);
        Assert.Equal(second, late.Due);
        Assert.Equal(9 * second, late.Now);
        Assert.Equal(clock.GetUtcNow(), late.UtcNow);
        clock.Advance(second);
        await PulseAndDrain();
        Assert.Equal(2, turns.Count);
        Assert.Equal(10 * second, turns[1].Due);
    }

    [Theory]
    [InlineData("items")]
    [InlineData("bytes")]
    [InlineData("time")]
    public async Task BatchLimitYieldsToAnotherReadyRegionBetweenWholeCommands(string limit)
    {
        var clock = new ManualRegionTime();
        var limits = new RegionLimits
        {
            Workers = 1,
            MaxBatchItems = limit == "items" ? 1 : 16,
            MaxBatchBytes = limit == "bytes" ? 8 : 128,
            MaxBatchTime = TimeSpan.FromMilliseconds(10)
        };
        await using var runtime = new RegionRuntime(limits, clock, automaticTimers: false);
        var hot = runtime.AddRegion(Map);
        var cold = runtime.AddRegion(Neighbour);
        var entered = Signal();
        var release = Signal();
        var order = new ConcurrentQueue<string>();
        try
        {
            Assert.Equal(Admission.Accepted, hot.TryPost(async _ =>
            {
                order.Enqueue("start");
                entered.SetResult();
                await release.Task.WaitAsync(Watchdog);
                if (limit == "time") clock.Advance(limits.MaxBatchTime);
                order.Enqueue("finish");
            }, bytes: 8));
            await entered.Task.WaitAsync(Watchdog);
            Assert.Equal(Admission.Accepted, cold.TryPost(_ =>
            {
                order.Enqueue("neighbour");
                return ValueTask.CompletedTask;
            }));
            Assert.Equal(Admission.Accepted, hot.TryPost(_ =>
            {
                order.Enqueue("next");
                return ValueTask.CompletedTask;
            }));
        }
        finally { release.TrySetResult(); }

        await runtime.StopAsync();
        Assert.Equal(new[] { "start", "finish", "neighbour", "next" }, order);
        Assert.Equal(2, hot.Stats.Batches);
        Assert.Equal(1, runtime.Stats.PeakConcurrency);
    }

    [Fact]
    public async Task TwoRegionsCanRunConcurrentlyButNeverShareOneWriter()
    {
        await using var runtime = new RegionRuntime(new RegionLimits { Workers = 2 }, new ManualRegionTime(), automaticTimers: false);
        var first = runtime.AddRegion(Map);
        var second = runtime.AddRegion(Neighbour);
        var entered = Signal();
        var other = Signal();
        var release = Signal();
        int writes = 0;
        try
        {
            Assert.Equal(Admission.Accepted, first.TryPost(async _ =>
            {
                entered.SetResult();
                await release.Task.WaitAsync(Watchdog);
            }));
            await entered.Task.WaitAsync(Watchdog);
            Assert.Equal(Admission.Accepted, first.TryPost(_ =>
            {
                Interlocked.Increment(ref writes);
                return ValueTask.CompletedTask;
            }));
            Assert.Equal(Admission.Accepted, second.TryPost(_ =>
            {
                other.SetResult();
                return ValueTask.CompletedTask;
            }));
            await other.Task.WaitAsync(Watchdog);
            Assert.Equal(0, Volatile.Read(ref writes));
            Assert.Equal(2, runtime.Stats.PeakConcurrency);
        }
        finally { release.TrySetResult(); }
        await runtime.StopAsync();
        Assert.Equal(1, writes);
        Assert.Equal(1, first.Stats.PeakConcurrency);
        Assert.Equal(1, second.Stats.PeakConcurrency);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task PostRacingTheEndOfTheLastTurnAlwaysWakesTheRegion(int workers)
    {
        var limits = new RegionLimits { Workers = workers, MaxBatchItems = 1 };
        await using var runtime = new RegionRuntime(limits, new ManualRegionTime(), automaticTimers: false);
        var region = runtime.AddRegion(Map);
        const int rounds = 512;
        int active = 0, overlaps = 0;
        for (int i = 0; i < rounds; i++)
        {
            var finishing = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.Equal(Admission.Accepted, region.TryPost(async turn =>
            {
                if (Interlocked.Increment(ref active) != 1) Interlocked.Increment(ref overlaps);
                finishing.SetResult(turn.Step);
                // Repost from the producer while this is still the only item, or just after release.
                await Task.Yield();
                Interlocked.Decrement(ref active);
            }));
            Assert.Equal(i + 1, await finishing.Task.WaitAsync(Watchdog));
        }
        await runtime.StopAsync();
        Assert.Equal(0, active);
        Assert.Equal(0, overlaps);
        Assert.Equal(rounds, region.Stats.Processed);
        Assert.Equal(1, region.Stats.PeakConcurrency);
    }
}
