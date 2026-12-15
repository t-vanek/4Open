using System.Threading.Channels;
using FourOpen.Admin.Client;

namespace FourOpen.Admin.Client.Tests;

public sealed class EventStreamTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    private sealed record First(int Value) : IAdminEvent;
    private sealed record Second : IAdminEvent;

    private sealed class Recorder : IEventHandler<First>
    {
        public readonly Channel<int> Values = Channel.CreateUnbounded<int>();
        public ValueTask HandleAsync(First item, CancellationToken ct) =>
            Values.Writer.WriteAsync(item.Value, ct);
    }

    [Fact]
    public async Task TypedHandlersAndCatchAllReceiveOrderedIndependentCopies()
    {
        var hub = new SessionEvents();
        IEventStream events = hub;
        var recorder = new Recorder();
        var all = Channel.CreateUnbounded<IAdminEvent>();
        await using var filtered = events.Subscribe(recorder);
        await using var every = events.Subscribe<IAdminEvent>(all.Writer.WriteAsync);
        IAdminEvent[] sent = [new First(1), new Second(), new First(2)];
        foreach (var item in sent) hub.Publish(item);
        foreach (var item in sent)
            Assert.Same(item, await all.Reader.ReadAsync().AsTask().WaitAsync(Limit));
        Assert.Equal(1, await recorder.Values.Reader.ReadAsync().AsTask().WaitAsync(Limit));
        Assert.Equal(2, await recorder.Values.Reader.ReadAsync().AsTask().WaitAsync(Limit));
        Assert.Equal(0, filtered.DroppedCount);
    }

    [Fact]
    public async Task FullQueueDropsOnlyTheSlowSubscribersOldestWaitingItems()
    {
        var diagnostics = new DiagnosticsState();
        var hub = new SessionEvents(diagnostics);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = Channel.CreateUnbounded<int>();
        var fast = new Recorder();
        await using var a = hub.Subscribe<First>(async (item, ct) =>
        {
            await slow.Writer.WriteAsync(item.Value, ct);
            if (item.Value == 0) await release.Task.WaitAsync(ct);
        }, capacity: 2);
        await using var b = hub.Subscribe<First>(fast.HandleAsync);
        hub.Publish(new First(0));
        Assert.Equal(0, await slow.Reader.ReadAsync().AsTask().WaitAsync(Limit));
        for (int i = 1; i <= 5; i++) hub.Publish(new First(i));
        for (int i = 0; i <= 5; i++)
            Assert.Equal(i, await fast.Values.Reader.ReadAsync().AsTask().WaitAsync(Limit));
        Assert.Equal(0, b.DroppedCount);
        Assert.Equal(3, a.DroppedCount);
        Assert.Equal(6, diagnostics.EventsPublished);
        Assert.Equal(3, diagnostics.DeliveriesDropped);
        release.SetResult();
        Assert.Equal(4, await slow.Reader.ReadAsync().AsTask().WaitAsync(Limit));
        Assert.Equal(5, await slow.Reader.ReadAsync().AsTask().WaitAsync(Limit));
    }

    [Fact]
    public async Task FailureDetachesOnlyTheThrowingHandler()
    {
        var hub = new SessionEvents();
        int calls = 0;
        await using var failed = hub.Subscribe<First>((_, _) =>
        {
            Interlocked.Increment(ref calls);
            throw new InvalidOperationException("Bad callback");
        });
        var healthy = new Recorder();
        await using var other = hub.Subscribe<First>(healthy.HandleAsync);
        hub.Publish(new First(1));
        await failed.Completion.WaitAsync(Limit);
        Assert.IsType<InvalidOperationException>(failed.Error);
        hub.Publish(new First(2));
        Assert.Equal(1, await healthy.Values.Reader.ReadAsync().AsTask().WaitAsync(Limit));
        Assert.Equal(2, await healthy.Values.Reader.ReadAsync().AsTask().WaitAsync(Limit));
        Assert.Equal(1, calls);
        Assert.Null(other.Error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClosingOrUnsubscribingCancelsRunningCallbackAndDiscardsBacklog(bool close)
    {
        var hub = new SessionEvents();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        await using var sub = hub.Subscribe<First>(async (_, ct) =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        });
        hub.Publish(new First(1));
        await entered.Task.WaitAsync(Limit);
        hub.Publish(new First(2));
        if (close) hub.Close();
        else sub.Dispose();
        await sub.Completion.WaitAsync(Limit);
        sub.Dispose();
        hub.Publish(new First(3));
        Assert.Equal(1, calls);
        Assert.Null(sub.Error);
        if (close)
            Assert.Throws<ObjectDisposedException>(() => hub.Subscribe<First>(new Recorder().HandleAsync));
    }

    [Fact]
    public async Task AsyncHandlerCanUnsubscribeItself()
    {
        var hub = new SessionEvents();
        int calls = 0;
        IEventSubscription? self = null;
        self = hub.Subscribe<First>(async (_, _) =>
        {
            await Task.Yield();
            Interlocked.Increment(ref calls);
            await self!.DisposeAsync();
        });
        hub.Publish(new First(1));
        hub.Publish(new First(2));
        await self.Completion.WaitAsync(Limit);
        Assert.Equal(1, calls);
        Assert.Null(self.Error);
        await self.DisposeAsync();
    }

    [Fact]
    public void InvalidCapacityRejectedBeforeRegistration()
    {
        var hub = new SessionEvents();
        Assert.Throws<ArgumentOutOfRangeException>(() => hub.Subscribe<First>(new Recorder().HandleAsync, 0));
    }
}
