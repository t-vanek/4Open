using FourOpen.Game;
using FourOpen.Game.Runtime;
using Xunit;

namespace TMap.Server.Tests;

public class RegionIsolationTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly RegionKey Key = new(new EntitySpace(1, 2), "west");
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static ValueTask Empty(RegionTurn _) => ValueTask.CompletedTask;

    [Fact]
    public async Task FailedTurnClosesAdmissionBeforeReturningItsSlotAndDoesNotPoisonOtherRegions()
    {
        var runtime = new RegionRuntime(new RegionLimits { MaxItems = 1, Workers = 1 });
        var west = runtime.AddRegion(Key);
        var east = runtime.AddRegion(Key with { Name = "east" });
        var started = Signal();
        var release = Signal();
        var io = Signal();
        var failure = new InvalidDataException("bad turn");
        int completions = 0;
        var healthy = Signal();
        west.Schedule(TimeSpan.FromMinutes(1), Empty);
        Assert.Equal(Admission.Accepted, west.TryPost(async turn =>
        {
            Assert.Equal(Admission.Accepted, turn.TryStartIo(Guid.NewGuid(), 8, async () =>
            {
                await io.Task.WaitAsync(Timeout);
                return true;
            }, (_, _) => completions++));
            started.SetResult();
            await release.Task.WaitAsync(Timeout);
            throw failure;
        }));

        try
        {
            await started.Task.WaitAsync(Timeout);
            var waiting = west.PostAsync(Empty, kind: RegionInput.Durable).AsTask();
            Assert.False(waiting.IsCompleted);
            Assert.Equal(Admission.Accepted, east.TryPost(_ => { healthy.SetResult(); return ValueTask.CompletedTask; }));
            release.SetResult();
            Assert.Equal(Admission.Faulted, await waiting.WaitAsync(Timeout));
            Assert.Same(failure, await west.Faulted.WaitAsync(Timeout));
            Assert.Equal(Admission.Faulted, west.TryPost(Empty));
            await healthy.Task.WaitAsync(Timeout);
            Assert.False(runtime.StopAsync().IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            io.TrySetResult();
            var error = await Assert.ThrowsAsync<AggregateException>(() => runtime.StopAsync().WaitAsync(Timeout));
            Assert.Same(failure, Assert.Single(error.InnerExceptions).InnerException);
        }
        Assert.Equal(0, completions);
        Assert.Equal((0, 0, 0, 1L), (west.Stats.Items, west.Stats.Reservations, west.Stats.Timers, west.Stats.Failures));
        Assert.Equal((0, 0, 0), (runtime.Stats.Items, runtime.Stats.WaitingWriters, runtime.Stats.Reservations));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SmallArrivalsCannotOvertakeAParkedDurableWriter(bool global)
    {
        await using var runtime = new RegionRuntime(new RegionLimits { MaxBytes = 2, HostBytes = global ? 2 : 8 });
        var west = runtime.AddRegion(Key);
        var east = runtime.AddRegion(Key with { Name = "east" });
        var first = Signal();
        var second = Signal();
        var entered = Signal();
        var order = new List<int>();
        try
        {
            Assert.Equal(Admission.Accepted, west.TryPost(async _ => await first.Task.WaitAsync(Timeout)));
            Assert.Equal(Admission.Accepted, west.TryPost(async _ =>
            {
                entered.SetResult();
                await second.Task.WaitAsync(Timeout);
            }));
            var big = west.PostAsync(_ => { order.Add(1); return ValueTask.CompletedTask; }, 2, kind: RegionInput.Durable).AsTask();
            var small = west.PostAsync(_ => { order.Add(2); return ValueTask.CompletedTask; }).AsTask();
            first.SetResult();
            await entered.Task.WaitAsync(Timeout);
            Assert.False(big.IsCompleted);
            Assert.False(small.IsCompleted);
            Assert.Equal(Admission.Full, west.TryPost(Empty));
            // While the large input cannot fit locally another region can use spare host capacity.
            Assert.Equal(Admission.Accepted, east.TryPost(Empty));
            second.SetResult();
            Assert.Equal(Admission.Accepted, await big.WaitAsync(Timeout));
            Assert.Equal(Admission.Accepted, await small.WaitAsync(Timeout));
        }
        finally { first.TrySetResult(); second.TrySetResult(); }

        await runtime.StopAsync().WaitAsync(Timeout);
        Assert.Equal(new[] { 1, 2 }, order);
    }

    [Fact]
    public async Task CancellationReleasesHostCapacityForOtherParkedProducers()
    {
        await using var runtime = new RegionRuntime(new RegionLimits { HostBytes = 3 });
        var west = runtime.AddRegion(Key);
        var east = runtime.AddRegion(Key with { Name = "east" });
        var release = Signal();
        using var cancel = new CancellationTokenSource();
        try
        {
            Assert.Equal(Admission.Accepted, east.TryPost(async _ => await release.Task.WaitAsync(Timeout), 2));
            var big = west.PostAsync(Empty, 3, cancellationToken: cancel.Token).AsTask();
            Assert.Equal(Admission.Full, east.TryPost(Empty));
            var small = east.PostAsync(Empty).AsTask();
            Assert.False(small.IsCompleted);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => big.WaitAsync(Timeout));
            Assert.Equal(Admission.Accepted, await small.WaitAsync(Timeout));
        }
        finally { release.SetResult(); }

        await runtime.StopAsync().WaitAsync(Timeout);
        Assert.Equal(2, east.Stats.Processed);
    }
}
