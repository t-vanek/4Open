using System.Threading.Channels;

namespace FourOpen.Admin.Client;

internal sealed class SessionEvents(DiagnosticsState? diagnostics = null) : IEventStream
{
    private readonly DiagnosticsState _diagnostics = diagnostics ?? new();
    private readonly object _gate = new();
    private readonly HashSet<ISink> _subscriptions = [];
    private bool _closed;

    public IEventSubscription Subscribe<T>(Func<T, CancellationToken, ValueTask> handler,
        int capacity = 64) where T : IAdminEvent
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            var subscription = new Subscription<T>(this, handler, capacity);
            _subscriptions.Add(subscription);
            return subscription;
        }
    }

    internal void Publish(IAdminEvent notification)
    {
        lock (_gate)
        {
            if (_closed) return;
            Interlocked.Increment(ref _diagnostics.EventsPublished);
            foreach (var sink in _subscriptions) sink.Offer(notification);
        }
    }

    internal void Close()
    {
        lock (_gate)
        {
            _closed = true;
            foreach (var sink in _subscriptions) sink.Stop();
            _subscriptions.Clear();
        }
    }

    private void Remove(ISink sink)
    {
        lock (_gate)
            if (_subscriptions.Remove(sink)) sink.Stop();
    }

    private interface ISink
    {
        void Offer(IAdminEvent notification);
        void Stop();
    }

    private sealed class Subscription<T> : ISink, IEventSubscription where T : IAdminEvent
    {
        // A callback can unsubscribe itself across awaits. Do not have it
        // await its own worker, or retain the subscription in child contexts.
        private static readonly AsyncLocal<object?> Running = new();
        private readonly object _identity = new();
        private readonly SessionEvents _owner;
        private readonly Channel<T> _queue;
        private readonly CancellationTokenSource _stop = new();
        private Task _cancelling = Task.CompletedTask;
        private long _dropped;

        public Subscription(SessionEvents owner, Func<T, CancellationToken, ValueTask> handler, int capacity)
        {
            _owner = owner;
            _queue = Channel.CreateBounded<T>(new BoundedChannelOptions(capacity)
            {
                SingleReader = true,
                AllowSynchronousContinuations = false,
                FullMode = BoundedChannelFullMode.DropOldest
            }, _ =>
            {
                Interlocked.Increment(ref _dropped);
                Interlocked.Increment(ref _owner._diagnostics.DeliveriesDropped);
                _owner._diagnostics.Emit(AdminLogLevel.Warning, AdminLogEvent.EventDropped);
            });
            Completion = Task.Run(() => ConsumeAsync(handler));
        }

        public long DroppedCount => Interlocked.Read(ref _dropped);
        public Task Completion { get; }
        public Exception? Error { get; private set; }

        public void Offer(IAdminEvent notification)
        {
            if (notification is T match) _queue.Writer.TryWrite(match);
        }

        // Called once under the owner's lock. Cancellation callbacks can run
        // arbitrary application code, so never execute them on the receiver.
        public void Stop()
        {
            _cancelling = _stop.CancelAsync();
            _queue.Writer.TryComplete();
        }

        private async Task ConsumeAsync(Func<T, CancellationToken, ValueTask> handler)
        {
            Running.Value = _identity;
            var ct = _stop.Token;
            try
            {
                await foreach (var item in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    ct.ThrowIfCancellationRequested();
                    await handler(item, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) { Error = ex; }
            finally
            {
                Running.Value = null;
                Dispose();
                try { await _cancelling.ConfigureAwait(false); }
                catch (Exception ex) { Error ??= ex; }
                if (Error is not null)
                {
                    Interlocked.Increment(ref _owner._diagnostics.HandlerFailures);
                    _owner._diagnostics.Emit(AdminLogLevel.Error, AdminLogEvent.HandlerFailed, AdminErrorCode.Handler);
                }
                _stop.Dispose();
                while (_queue.Reader.TryRead(out _)) { }
            }
        }

        public void Dispose() => _owner.Remove(this);

        public async ValueTask DisposeAsync()
        {
            Dispose();
            if (Running.Value != _identity) await Completion.ConfigureAwait(false);
        }
    }
}
