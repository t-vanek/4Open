using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace FourOpen.Admin.Client;

internal sealed class AdminSession : IAdminSession
{
    private readonly ITransport _transport;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly RequestDispatcher _requests;
    private readonly SessionEvents _events;
    private Task _cancelling = Task.CompletedTask;
    private readonly Wire _wire;
    private readonly object _gate = new();
    private readonly HashSet<Channel<ClusterSnapshot>> _watchers = [];
    private readonly TaskCompletionSource<SessionEnd> _end = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Action _release;
    private readonly Task _receiver;
    private readonly Task _probes;
    private ClusterSnapshot _current;

    internal AdminSession(ITransport transport, Wire wire, SessionInfo info,
        ClusterSnapshot initial, TimeSpan timeout, TimeSpan? probeInterval, Action release)
    {
        _release = release;
        (_transport, _wire, Info, _current) = (transport, wire, info, initial);
        _requests = new RequestDispatcher(_gate, wire, info, timeout, _lifetime.Token, End);
        _events = new SessionEvents(wire.Diagnostics);
        wire.Diagnostics.Emit(AdminLogLevel.Information, AdminLogEvent.SessionReady, duration: wire.Diagnostics.Elapsed);
        _probes = probeInterval is { } interval ? ProbeAsync(interval) : Task.CompletedTask;
        _receiver = Task.Run(ReceiveAsync);
    }

    public SessionDiagnostics Diagnostics
    {
        get { lock (_gate) return _wire.Diagnostics.Snapshot(_requests.Statistics); }
    }

    public IEventStream Events => _events;
    public IRequestDispatcher Requests => _requests;
    public SessionInfo Info { get; }
    public ClusterSnapshot Current => Volatile.Read(ref _current);
    public Task<SessionEnd> Completion => _end.Task;

    public async IAsyncEnumerable<ClusterSnapshot> WatchAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var channel = Channel.CreateBounded<ClusterSnapshot>(new BoundedChannelOptions(1)
        {
            SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest
        });
        ClusterSnapshot first;
        lock (_gate)
        {
            if (Completion.IsCompleted) yield break;
            _watchers.Add(channel);
            first = Current;
        }
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return first;
            await foreach (var next in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                yield return next;
        }
        finally { lock (_gate) _watchers.Remove(channel); }
    }

    public async Task<ClusterSnapshot> RefreshServicesAsync(CancellationToken cancellationToken = default)
    {
        var response = await Requests.SendAsync(new GetServicesRequest(), cancellationToken).ConfigureAwait(false);
        return response.Snapshot;
    }

    private async Task ProbeAsync(TimeSpan interval)
    {
        var ct = _lifetime.Token;
        var diagnostics = _wire.Diagnostics;
        var delay = interval;
        try
        {
            while (true)
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
                Task<ServiceListResponse> reply;
                lock (_gate)
                {
                    if (Completion.IsCompleted) return;
                    delay = _requests.ProbeDelay(interval);
                    if (delay.TotalMilliseconds >= 1) continue;
                    delay = interval;
                    diagnostics.ProbesStarted++;
                    diagnostics.Emit(AdminLogLevel.Debug, AdminLogEvent.ProbeStarted);
                    reply = _requests.SendAsync(new GetServicesRequest(), ct);
                }
                await reply.ConfigureAwait(false);
                lock (_gate)
                {
                    if (Completion.IsCompleted) return;
                    diagnostics.LastProbeSuccess = DateTimeOffset.UtcNow;
                    diagnostics.Emit(AdminLogLevel.Debug, AdminLogEvent.ProbeSucceeded);
                }
            }
        }
        catch (Exception error)
        {
            // Wire failures and timeouts already end the session through the dispatcher.
            // A denied or unsupported probe must not cause a new login loop.
            lock (_gate)
            {
                if (Completion.IsCompleted) return;
                diagnostics.ProbeDisabledBy = AdminErrors.Classify(error);
                diagnostics.Emit(AdminLogLevel.Warning, AdminLogEvent.ProbeDisabled, diagnostics.ProbeDisabledBy);
            }
        }
    }

    private async Task ReceiveAsync()
    {
        try
        {
            while (!Completion.IsCompleted)
            {
                var message = await _wire.ReadMessageAsync(_lifetime.Token).ConfigureAwait(false);
                var next = message switch
                {
                    ServiceListResponse list => list.Snapshot,
                    SnapshotChanged update => update.Snapshot,
                    _ => null
                };
                lock (_gate)
                {
                    if (Completion.IsCompleted) return;
                    if (next is not null)
                    {
                        Volatile.Write(ref _current, next);
                        foreach (var watcher in _watchers) watcher.Writer.TryWrite(next);
                    }
                    if (message is IAdminEvent notification)
                    {
                        if (notification is AutoStartChanged change) _requests.Observe(change);
                        _events.Publish(notification);
                    }
                    else
                    {
                        _requests.Dispatch(message);
                        if (next is not null) _events.Publish(new SnapshotChanged(next));
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            End(AdminErrors.EndReason(ex), ex);
        }
        finally
        {
            // End cancels any in-flight send. Only this loop releases the transport.
            Task drain;
            lock (_gate) drain = Task.WhenAll(_requests.Worker, _cancelling, _probes);
            try { await drain.ConfigureAwait(false); }
            finally
            {
                _lifetime.Dispose();
                try { await _transport.DisposeAsync().ConfigureAwait(false); }
                catch (Exception cleanup)
                {
                    _wire.Diagnostics.Emit(AdminLogLevel.Error, AdminLogEvent.CleanupFailed, AdminErrors.Classify(cleanup));
                    throw;
                }
                finally { _release(); }
            }
        }
    }

    private void End(SessionEnd reason, Exception error)
    {
        lock (_gate)
        {
            if (_end.Task.IsCompleted) return;
            _requests.Close(error);
            _wire.Diagnostics.End(reason, error);
            _end.SetResult(reason);
            _events.Close();
            foreach (var watcher in _watchers) watcher.Writer.TryComplete();
            _watchers.Clear();
            _cancelling = _lifetime.CancelAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        End(SessionEnd.Disposed, new ObjectDisposedException(nameof(AdminSession)));
        await _receiver.ConfigureAwait(false);
    }
}
