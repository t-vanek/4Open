using System.Diagnostics;

namespace FourOpen.Admin.Client;

/// <summary>
/// One writer per session. Control has no request ID, even on a denial.
/// Equal queries share a reply only within the same run of reads.
/// Writes always occupy their own FIFO slot.
/// The session and dispatcher use the same gate to publish a snapshot and
/// resolve its waiters atomically with respect to shutdown.
/// </summary>
internal sealed class RequestDispatcher(
    object gate, Wire wire, SessionInfo info, TimeSpan timeout, CancellationToken lifetime,
    Action<SessionEnd, Exception> end) : IRequestDispatcher
{
    private const int MaxOutstanding = 64;
    private readonly List<Pending> _queue = [];
    private long _accepted, _shared, _rejected, _succeeded, _failed, _cancelled;
    private TimeSpan? _lastDuration;
    private long _lastReply = Stopwatch.GetTimestamp();

    // Called under the session gate. Busy requests already have their own deadline.
    internal TimeSpan ProbeDelay(TimeSpan interval) =>
        _queue.Count == 0 ? interval - Stopwatch.GetElapsedTime(_lastReply) : interval;
    internal RequestStatistics Statistics => new(_accepted, _shared, _rejected, _succeeded,
        _failed, _cancelled, _queue.Count, _lastDuration);

    private Pending? _active;
    private bool _closed;
    private bool _running;
    internal Task Worker { get; private set; } = Task.CompletedTask;

    public Task<TResponse> SendAsync<TResponse>(IRequest<TResponse> request,
        CancellationToken cancellationToken = default) where TResponse : IAdminMessage
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            var query = request switch
            {
                SetAutoStartRequest => AdminQuery.SetAutoStart,
                GetServicesRequest => AdminQuery.Services,
                GetPreVersionsRequest => AdminQuery.PreVersions,
                _ => AdminQuery.Extension
            };
            try { wire.ValidateRequest(request, info); }
            catch (Exception ex)
            {
                _rejected++;
                wire.Diagnostics.Emit(AdminLogLevel.Warning, AdminLogEvent.RequestRejected,
                    AdminErrors.Classify(ex), query: query);
                throw;
            }
            // A read queued after a write cannot use a response from before that write.
            var pending = request is SetAutoStartRequest ? null : FindShared(request, typeof(TResponse));
            if (pending is null)
            {
                if (_queue.Count >= MaxOutstanding)
                {
                    _rejected++;
                    wire.Diagnostics.Emit(AdminLogLevel.Warning, AdminLogEvent.QueueFull,
                        AdminErrorCode.InvalidState, query: query);
                    throw new InvalidOperationException("The session request queue is full.");
                }
                pending = new Pending(++_accepted, query, request, typeof(TResponse), cancellationToken);
                _queue.Add(pending);
                wire.Diagnostics.Emit(AdminLogLevel.Debug, AdminLogEvent.RequestQueued, requestId: pending.Id, query: query);
            }
            else
            {
                _shared++;
                wire.Diagnostics.Emit(AdminLogLevel.Debug, AdminLogEvent.RequestShared, requestId: pending.Id, query: query);
            }
            pending.Waiters++;
            if (!_running)
            {
                _running = true;
                Worker = Task.Run(RunAsync);
            }
            return WaitAsync<TResponse>(pending, cancellationToken);
        }
    }

    private Pending? FindShared(IRequest request, Type response)
    {
        for (int i = _queue.Count - 1; i >= 0; i--)
        {
            var item = _queue[i];
            if (item.IsWrite) break;
            if (item.ResponseType == response && item.Request.GetType() == request.GetType()
                && item.Request.Equals(request)) return item;
        }
        return null;
    }

    private async Task<TResponse> WaitAsync<TResponse>(Pending pending, CancellationToken ct)
        where TResponse : IAdminMessage
    {
        try
        {
            return (TResponse)await pending.Reply.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (pending.IsWrite && ct.IsCancellationRequested)
        {
            // Cancellation can withdraw a queued write. Once dispatched, report its
            // actual outcome (bounded by the deadline), never imply it was withdrawn.
            lock (gate)
                if (pending.Started is null) throw;
            return (TResponse)await pending.Reply.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (gate)
            {
                // Once sent, the reply must be consumed even if every caller leaves.
                if (--pending.Waiters == 0 && pending != _active && _queue.Remove(pending))
                {
                    _cancelled++;
                    wire.Diagnostics.Emit(AdminLogLevel.Debug, AdminLogEvent.RequestCancelled,
                        AdminErrorCode.Cancelled, pending.Id, pending.Query);
                }
            }
        }
    }

    private async Task RunAsync()
    {
        while (true)
        {
            Pending item;
            lock (gate)
            {
                if (_queue.Count == 0)
                {
                    _running = false;
                    return;
                }
                item = _queue[0];
                if (item.IsWrite && item.Cancellation.IsCancellationRequested)
                {
                    _queue.RemoveAt(0);
                    _cancelled++;
                    wire.Diagnostics.Emit(AdminLogLevel.Debug, AdminLogEvent.RequestCancelled,
                        AdminErrorCode.Cancelled, item.Id, item.Query);
                    item.Reply.TrySetCanceled(item.Cancellation);
                    continue;
                }
                _active = item;
                item.Started = Stopwatch.GetTimestamp();
                wire.Diagnostics.Emit(AdminLogLevel.Debug, AdminLogEvent.RequestStarted,
                    requestId: item.Id, query: item.Query);
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            deadline.CancelAfter(timeout);
            try
            {
                await wire.SendAsync(item.Request, deadline.Token).ConfigureAwait(false);
                // Auto-start is broadcast, not a private acknowledgement. Control processes
                // frames in order. Drain a private status reply before admitting another request.
                if (item.IsWrite)
                    await wire.SendAsync(new GetServicesRequest(), deadline.Token).ConfigureAwait(false);
                await item.Reply.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                // An unanswered query makes later replies ambiguous. Never retry it.
                lock (gate)
                {
                    if (_active != item) continue;
                    end(SessionEnd.Timeout, new TimeoutException($"{item.Request.GetType().Name} timed out."));
                }
                return;
            }
            catch (UnauthorizedAccessException) when (item.Reply.Task.IsCompleted) { }
            catch (Exception ex) { end(AdminErrors.EndReason(ex), ex); return; }
        }
    }

    internal void Observe(AutoStartChanged change)
    {
        if (_active is { IsWrite: true } item) item.Observed = change.Enabled;
    }

    // Called by the session under the shared gate. Never match queued requests.
    internal void Dispatch(IAdminMessage message)
    {
        if (_active is not { } item) return;
        if (item.Request is SetAutoStartRequest command)
        {
            if (message is RequestDenied)
            {
                item.Denied = true;
                return;
            }
            if (message is not ServiceListResponse) return;
            message = item.Denied ? new RequestDenied() :
                new AutoStartResult(item.Observed == command.Enabled ? WriteOutcome.Observed : WriteOutcome.Unknown);
        }
        else if (message is not RequestDenied && !item.ResponseType.IsInstanceOfType(message)) return;
        _lastReply = Stopwatch.GetTimestamp();
        _queue.Remove(item);
        _active = null;
        if (message is RequestDenied)
        {
            Fail(item, new UnauthorizedAccessException("Control denied the request."));
            return;
        }
        _lastDuration = Stopwatch.GetElapsedTime(item.Started!.Value);
        if (message is AutoStartResult { Outcome: WriteOutcome.Unknown })
        {
            Unconfirmed(item, null, _lastDuration);
            return;
        }
        _succeeded++;
        wire.Diagnostics.Emit(AdminLogLevel.Debug, AdminLogEvent.RequestSucceeded,
            requestId: item.Id, query: item.Query, duration: _lastDuration);
        item.Reply.TrySetResult(message);
    }

    private void Fail(Pending item, Exception error)
    {
        TimeSpan? duration = null;
        if (item.Started is { } start) _lastDuration = duration = Stopwatch.GetElapsedTime(start);
        if (item.Denied && error is not UnauthorizedAccessException)
            error = new UnauthorizedAccessException("Control denied the request.");
        var code = AdminErrors.Classify(error);
        if (item.IsWrite && item.Started.HasValue && !item.Denied)
        {
            Unconfirmed(item, code, duration);
            return;
        }
        _failed++;
        wire.Diagnostics.Emit(code == AdminErrorCode.Disposed ? AdminLogLevel.Debug : AdminLogLevel.Warning,
            AdminLogEvent.RequestFailed, code, item.Id, item.Query, duration);
        item.Reply.TrySetException(error);
    }

    private void Unconfirmed(Pending item, AdminErrorCode? error, TimeSpan? duration)
    {
        _failed++;
        wire.Diagnostics.Emit(AdminLogLevel.Warning, AdminLogEvent.WriteUnconfirmed,
            error, item.Id, item.Query, duration);
        item.Reply.TrySetResult(new AutoStartResult(WriteOutcome.Unknown));
    }

    internal void Close(Exception error)
    {
        _closed = true;
        foreach (var item in _queue) Fail(item, error);
        _queue.Clear();
        _active = null;
    }

    private sealed class Pending(long id, AdminQuery query, IRequest request, Type responseType,
        CancellationToken cancellation)
    {
        public bool IsWrite => Request is SetAutoStartRequest;
        public CancellationToken Cancellation { get; } = cancellation;
        public bool? Observed { get; set; }
        public bool Denied { get; set; }
        public long Id { get; } = id;
        public AdminQuery Query { get; } = query;
        public long? Started { get; set; }
        public IRequest Request { get; } = request;
        public Type ResponseType { get; } = responseType;
        public TaskCompletionSource<IAdminMessage> Reply { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Waiters { get; set; }
    }
}
