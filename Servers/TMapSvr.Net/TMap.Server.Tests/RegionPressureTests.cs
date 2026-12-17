using System.Collections.Concurrent;
using FourOpen.Game;
using FourOpen.Game.Runtime;
using Xunit;
using Xunit.Abstractions;

namespace TMap.Server.Tests;

public class RegionPressureTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly RegionKey Map = new(new EntitySpace(1, 2), "map", 7);
    private static readonly Guid Player = new("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Other = new("00000000-0000-0000-0000-000000000002");
    private static ValueTask Empty(RegionTurn _) => ValueTask.CompletedTask;

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task FullQueueStillDeliversTimerDisconnectAndOneDelayedWriteBeforeConflicts(int workers)
    {
        var limits = new RegionLimits
        {
            Workers = workers, MaxItems = 4, MaxBytes = 64, MaxBatchItems = 1,
            MaxCompletions = 1, CompletionBytes = 32, MaxDisconnects = 1
        };
        var clock = new ManualRegionTime();
        await using var runtime = new RegionRuntime(limits, clock, automaticTimers: false);
        var region = runtime.AddRegion(Map);
        var sql = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var issued = Signal();
        var independent = Signal();
        var tick1 = Signal();
        var tick2 = Signal();
        var trace = new ConcurrentQueue<RegionTurn>();
        IoResult<int>? result = null;
        ValueTask Record(RegionTurn turn)
        {
            trace.Enqueue(turn);
            return ValueTask.CompletedTask;
        }

        using var first = region.Schedule(TimeSpan.FromMilliseconds(100), turn =>
        {
            trace.Enqueue(turn);
            tick1.SetResult();
            return ValueTask.CompletedTask;
        });
        using var second = region.Schedule(TimeSpan.FromMilliseconds(200), turn =>
        {
            trace.Enqueue(turn);
            tick2.SetResult();
            return ValueTask.CompletedTask;
        });
        try
        {
            Assert.Equal(Admission.Accepted, region.TryPost(turn =>
            {
                trace.Enqueue(turn);
                turn.TryStartIo(Player, 32, () =>
                {
                    issued.SetResult();
                    return sql.Task;
                }, (completion, reply) =>
                {
                    result = reply;
                    trace.Enqueue(completion);
                });
                return ValueTask.CompletedTask;
            }, resource: Player, kind: RegionInput.Durable));
            await issued.Task.WaitAsync(Watchdog);
            Assert.Equal(Admission.Accepted, region.TryPost(turn =>
            {
                trace.Enqueue(turn);
                independent.SetResult();
                return ValueTask.CompletedTask;
            }, resource: Other));
            await independent.Task.WaitAsync(Watchdog);
            clock.Advance(TimeSpan.FromMilliseconds(100));
            runtime.Pulse();
            await tick1.Task.WaitAsync(Watchdog);

            // All ordinary slots now wait for the same key. No slot can be freed before completion.
            foreach (var kind in new[] { RegionInput.Durable, RegionInput.Command, RegionInput.Transfer, RegionInput.Command })
                Assert.Equal(Admission.Accepted, region.TryPost(Record, 16, Player, kind));
            Assert.Equal(Admission.Accepted, region.TryPost(Record, resource: Player, kind: RegionInput.Disconnect));
            Assert.Equal(Admission.Full, region.TryPost(Record, resource: Other, kind: RegionInput.Disconnect));
            const int attempts = 4096;
            Func<RegionTurn, ValueTask> submit = Empty;
            int rejected = 0;
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < attempts; i++)
                if (region.TryPost(submit, resource: Other, kind: RegionInput.Durable) == Admission.Full) rejected++;
            allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
            Assert.Equal(attempts, rejected);
            clock.Advance(TimeSpan.FromMilliseconds(100));
            runtime.Pulse();
            await tick2.Task.WaitAsync(Watchdog);
            Assert.Equal(4, trace.Count);
            var full = region.Stats;
            Assert.Equal((4, 64L, 1, 32L, 1), (full.Items, full.Bytes, full.Reservations, full.ReservedBytes, full.Disconnects));
            Assert.Equal(rejected + 1, full.Rejected);
            output.WriteLine($"workers={workers} peak writers={full.PeakConcurrency} rejected={full.Rejected} " +
                $"peak items={full.PeakItems} input bytes={full.PeakBytes} reserved bytes={full.ReservedBytes} " +
                $"producer bytes allocated during {rejected} rejections={allocated}");
        }
        finally { sql.TrySetResult(42); }
        await runtime.StopAsync().WaitAsync(Watchdog);

        var turns = trace.ToArray();
        Assert.Equal(new[]
        {
            RegionInput.Durable, RegionInput.Command, RegionInput.Timer, RegionInput.Timer,
            RegionInput.Completion, RegionInput.Durable, RegionInput.Command, RegionInput.Transfer,
            RegionInput.Command, RegionInput.Disconnect
        }, turns.Select(t => t.Kind));
        Assert.Equal(TimeSpan.FromMilliseconds(200), turns[4].Now);
        Assert.True(turns[4].Sequence > turns[5].Sequence);
        Assert.Equal(turns.Skip(5).Select(t => t.Sequence).Order(), turns.Skip(5).Select(t => t.Sequence));
        Assert.Equal(Enumerable.Range(1, turns.Length).Select(i => (long)i), turns.Select(t => t.Step));
        Assert.Equal(new IoResult<int>(42, null), result);
        var done = region.Stats;
        Assert.Equal((0, 0L, 0, 0L, 0), (done.Items, done.Bytes, done.Reservations, done.ReservedBytes, done.Disconnects));
        Assert.Equal(1, done.PeakConcurrency);
        Assert.Equal(turns.Length, done.Processed);
    }

    [Fact]
    public async Task IoReservesKeysBytesAndSlotsBeforeIssuingAndReleasesOnFailureAndCancellation()
    {
        var limits = new RegionLimits { MaxCompletions = 2, CompletionBytes = 48 };
        await using var runtime = new RegionRuntime(limits, new ManualRegionTime(), automaticTimers: false);
        var region = runtime.AddRegion(Map);
        var third = new Guid("00000000-0000-0000-0000-000000000003");
        var outcomes = new List<Admission>();
        var completions = new List<IoResult<int>>();
        var accepted = Signal();
        var faulted = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new IOException("Unable to confirm the write.");
        int unexpectedCalls = 0;
        Exception? invalid = null;
        Task<int> Forbidden()
        {
            Interlocked.Increment(ref unexpectedCalls);
            return Task.FromResult(-1);
        }
        void Complete(RegionTurn _, IoResult<int> result) => completions.Add(result);
        try
        {
            Assert.Equal(Admission.Accepted, region.TryPost(turn =>
            {
                invalid = Record.Exception(() => turn.TryStartIo(Guid.Empty, 1, Forbidden, Complete));
                outcomes.Add(turn.TryStartIo(third, 49, Forbidden, Complete));
                outcomes.Add(turn.TryStartIo(Player, 32, () => faulted.Task, Complete));
                outcomes.Add(turn.TryStartIo(Player, 1, Forbidden, Complete));
                outcomes.Add(turn.TryStartIo(Other, 17, Forbidden, Complete));
                outcomes.Add(turn.TryStartIo(Other, 15, () => cancelled.Task, Complete));
                outcomes.Add(turn.TryStartIo(third, 1, Forbidden, Complete));
                accepted.SetResult();
                return ValueTask.CompletedTask;
            }));
            await accepted.Task.WaitAsync(Watchdog);
            Assert.IsAssignableFrom<ArgumentException>(invalid);
            Assert.Equal(new[]
            {
                Admission.TooLarge, Admission.Accepted, Admission.Conflict,
                Admission.Full, Admission.Accepted, Admission.Full
            }, outcomes);
            Assert.Equal(2, region.Stats.Reservations);
            Assert.Equal(47, region.Stats.ReservedBytes);
            Assert.Equal(Admission.Accepted, region.TryPost(turn =>
            {
                outcomes.Add(turn.TryStartIo(Player, 32, () => Task.FromResult(123), Complete));
                return ValueTask.CompletedTask;
            }, resource: Player));
        }
        finally
        {
            faulted.TrySetException(failure);
            cancelled.TrySetCanceled();
        }
        await runtime.StopAsync().WaitAsync(Watchdog);
        Assert.Equal(Admission.Accepted, outcomes[^1]);
        Assert.Equal(0, unexpectedCalls);
        Assert.Equal(3, completions.Count);
        Assert.Contains(completions, c => c.Error == failure);
        Assert.Contains(completions, c => c.Error is OperationCanceledException);
        Assert.Contains(new IoResult<int>(123, null), completions);
        Assert.Equal(0, region.Stats.Reservations);
        Assert.Equal(0, region.Stats.ReservedBytes);
        Assert.Equal(0, runtime.Stats.Reservations);
    }

    [Fact]
    public async Task AnOldTurnCannotReserveAgainAndExternalPostsCannotImpersonateInternalWork()
    {
        await using var runtime = new RegionRuntime(new RegionLimits(), new ManualRegionTime(), automaticTimers: false);
        var region = runtime.AddRegion(Map);
        Assert.Throws<ArgumentOutOfRangeException>(() => region.TryPost(Empty, kind: RegionInput.Timer));
        Assert.Throws<ArgumentOutOfRangeException>(() => region.TryPost(Empty, kind: RegionInput.Completion));
        Assert.Equal(Admission.TooLarge, region.TryPost(Empty, bytes: 2, kind: RegionInput.Disconnect));
        RegionTurn? previous = null;
        var next = Signal();
        var release = Signal();
        bool issued = false;
        try
        {
            Assert.Equal(Admission.Accepted, region.TryPost(turn =>
            {
                previous = turn;
                return ValueTask.CompletedTask;
            }));
            Assert.Equal(Admission.Accepted, region.TryPost(async _ =>
            {
                next.SetResult();
                await release.Task.WaitAsync(Watchdog);
            }));
            await next.Task.WaitAsync(Watchdog);
            Assert.NotNull(previous);
            Assert.Equal(Admission.Stale, previous.TryStartIo(Player, 1, () =>
            {
                issued = true;
                return Task.FromResult(1);
            }, (_, _) => { }));
        }
        finally { release.TrySetResult(); }
        await runtime.StopAsync().WaitAsync(Watchdog);
        Assert.False(issued);
        Assert.Equal(2, region.Stats.Processed);
        Assert.Equal(0, runtime.Stats.Reservations);
    }

    [Fact]
    public async Task ReplaceableTelemetryDoesNotOccupyWritersOrCrowdOutDurableCommands()
    {
        var limits = new RegionLimits { MaxItems = 4, MaxBytes = 16 };
        await using var runtime = new RegionRuntime(limits, new ManualRegionTime(), automaticTimers: false);
        var region = runtime.AddRegion(Map);
        var started = Signal();
        var release = Signal();
        try
        {
            Assert.Equal(Admission.Accepted, region.TryPost(async _ =>
            {
                started.SetResult();
                await release.Task.WaitAsync(Watchdog);
            }, bytes: 4, kind: RegionInput.Telemetry));
            await started.Task.WaitAsync(Watchdog);
            Assert.Equal(Admission.Accepted, region.TryPost(Empty, bytes: 4, kind: RegionInput.Telemetry));
            var excess = region.PostAsync(Empty, kind: RegionInput.Telemetry);
            Assert.True(excess.IsCompletedSuccessfully);
            Assert.Equal(Admission.Full, await excess);
            Assert.Equal(0, runtime.Stats.WaitingWriters);
            Assert.Equal(Admission.Accepted, region.TryPost(Empty, bytes: 8, kind: RegionInput.Durable));
            Assert.Equal(16, region.Stats.Bytes);
        }
        finally { release.TrySetResult(); }
        await runtime.StopAsync().WaitAsync(Watchdog);
        Assert.Equal(3, region.Stats.Processed);
    }

    [Fact]
    public async Task RegionHostAndParkedWritersHaveIndependentBudgetsIncludingRunningCommands()
    {
        var limits = new RegionLimits
        {
            Workers = 1, MaxRegions = 2, MaxItems = 3, MaxBytes = 32,
            HostItems = 4, HostBytes = 48, MaxWriters = 2, WriterBytes = 16
        };
        await using var runtime = new RegionRuntime(limits, new ManualRegionTime(), automaticTimers: false);
        var a = runtime.AddRegion(Map);
        Assert.Throws<InvalidOperationException>(() => runtime.AddRegion(Map with { Generation = 8 }));
        var b = runtime.AddRegion(Map with { Name = "second" });
        Assert.Throws<InvalidOperationException>(() => runtime.AddRegion(Map with { Name = "third" }));
        var started = Signal();
        var release = Signal();
        int delivered = 0;
        Task<Admission> waiting;
        try
        {
            Assert.Equal(Admission.Stale, a.TryPost(Empty, generation: Map.Generation - 1));
            Assert.Equal(Admission.TooLarge, a.TryPost(Empty, bytes: 33));
            Assert.Equal(Admission.Accepted, a.TryPost(async _ =>
            {
                started.SetResult();
                await release.Task.WaitAsync(Watchdog);
            }, bytes: 16));
            await started.Task.WaitAsync(Watchdog);
            Assert.Equal(Admission.Accepted, a.TryPost(Empty, bytes: 16));
            Assert.Equal(Admission.Full, a.TryPost(Empty));
            Assert.Equal(Admission.Full, b.TryPost(Empty, bytes: 17));
            Assert.Equal(Admission.Accepted, b.TryPost(Empty));
            Assert.Equal(Admission.Accepted, b.TryPost(Empty));
            Assert.Equal(Admission.Full, b.TryPost(Empty));
            Assert.Equal((4, 34L), (runtime.Stats.Items, runtime.Stats.Bytes));

            using var cancel = new CancellationTokenSource();
            var cancelled = a.PostAsync(Empty, bytes: 10, cancellationToken: cancel.Token).AsTask();
            Assert.Equal(Admission.Full, await b.PostAsync(Empty, bytes: 7).AsTask().WaitAsync(Watchdog));
            waiting = b.PostAsync(_ =>
            {
                delivered++;
                return ValueTask.CompletedTask;
            }, bytes: 5).AsTask();
            Assert.Equal(Admission.Full, await a.PostAsync(Empty).AsTask().WaitAsync(Watchdog));
            Assert.Equal((2, 15L), (runtime.Stats.WaitingWriters, runtime.Stats.WaitingBytes));
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(Watchdog));
            Assert.False(waiting.IsCompleted);
            Assert.Equal((1, 5L), (runtime.Stats.WaitingWriters, runtime.Stats.WaitingBytes));
        }
        finally { release.TrySetResult(); }

        Assert.Equal(Admission.Accepted, await waiting.WaitAsync(Watchdog));
        await runtime.StopAsync().WaitAsync(Watchdog);
        var drained = runtime.Stats;
        Assert.Equal((0, 0L, 0, 0L), (drained.Items, drained.Bytes, drained.WaitingWriters, drained.WaitingBytes));
        Assert.Equal(1, delivered);
        Assert.Equal(2, a.Stats.Processed);
        Assert.Equal(3, b.Stats.Processed);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task StopRejectsWaitingAndNewWritersButWaitsForReservedIoAndAcceptedTurns(int workers)
    {
        var clock = new ManualRegionTime();
        await using var runtime = new RegionRuntime(new RegionLimits { Workers = workers, MaxItems = 1 }, clock, automaticTimers: false);
        var region = runtime.AddRegion(Map);
        var sql = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = Signal();
        var trace = new List<string>();
        using var due = region.Schedule(TimeSpan.FromSeconds(1), _ =>
        {
            trace.Add("due");
            started.SetResult();
            return ValueTask.CompletedTask;
        });
        using var future = region.Schedule(TimeSpan.FromSeconds(2), _ =>
        {
            trace.Add("future");
            return ValueTask.CompletedTask;
        });
        try
        {
            Assert.Equal(Admission.Accepted, region.TryPost(turn =>
            {
                turn.TryStartIo(Player, 1, () => sql.Task, (_, result) => trace.Add($"sql={result.Value}"));
                return ValueTask.CompletedTask;
            }));
            clock.Advance(TimeSpan.FromSeconds(1));
            runtime.Pulse();
            await started.Task.WaitAsync(Watchdog);
            Assert.Equal(1, runtime.Stats.Reservations);
            Assert.Equal(Admission.Accepted, region.TryPost(_ =>
            {
                trace.Add("transfer");
                return ValueTask.CompletedTask;
            }, resource: Player, kind: RegionInput.Transfer));
            var waiting = region.PostAsync(Empty).AsTask();
            Assert.False(waiting.IsCompleted);
            var stop = runtime.StopAsync();
            Assert.Equal(Admission.Stopped, await waiting.WaitAsync(Watchdog));
            Assert.Equal(Admission.Stopped, region.TryPost(Empty));
            Assert.Equal(Admission.Stopped, region.TryPost(Empty, kind: RegionInput.Disconnect));
            clock.Advance(TimeSpan.FromSeconds(5));
            runtime.Pulse();
            Assert.False(stop.IsCompleted);
        }
        finally { sql.TrySetResult(123); }
        await runtime.StopAsync().WaitAsync(Watchdog);
        Assert.Equal(new[] { "due", "sql=123", "transfer" }, trace);
        Assert.Equal(0, runtime.Stats.Reservations);
        Assert.Equal(0, runtime.Stats.WaitingWriters);
        Assert.Equal(0, region.Stats.Timers);
    }
}
