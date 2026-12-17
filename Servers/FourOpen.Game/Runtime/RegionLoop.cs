namespace FourOpen.Game.Runtime;

/// <summary>One local writer. All queue and reservation changes take the host admission lock.
/// Only game callbacks run outside that lock, under the exclusive worker claim.</summary>
public sealed class RegionLoop
{
    private readonly RegionRuntime _host;
    private readonly LinkedList<RegionWork> _pending = new();
    private readonly Dictionary<Guid, Guid> _busy = new();
    private readonly HashSet<Guid> _aliases = new();
    private readonly TaskCompletionSource<Exception> _fault = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private RegionTurn? _active;
    private long _sequence, _bytes, _peakBytes, _reservedBytes, _rejected, _processed, _batches;
    private int _items, _peakItems, _disconnects, _peakConcurrency, _executing;
    private RegionLimits Limits => _host.Limits;

    internal RegionLoop(RegionRuntime host, RegionKey key) => (_host, Key) = (host, key);
    internal bool Claimed;
    internal Exception? Failure { get; private set; }
    internal int Abandoned { get; private set; }
    internal HashSet<RegionTimer> Timers { get; } = new();
    public RegionKey Key { get; }
    public Task<Exception> Faulted => _fault.Task;
    public RegionStats Stats
    {
        get
        {
            lock (_host.Gate) return new(_items, _bytes, _busy.Count, _reservedBytes,
                _peakConcurrency, _rejected, _processed, Timers.Count, _disconnects,
                _peakItems, _peakBytes, _batches, Failure == null ? 0 : 1);
        }
    }

    public IDisposable Schedule(TimeSpan delay, Func<RegionTurn, ValueTask> run, TimeSpan? period = null) =>
        _host.Schedule(this, delay, run, period);

    public Admission TryPost(Func<RegionTurn, ValueTask> run, int bytes = 1, Guid resource = default,
        RegionInput kind = RegionInput.Command, long? generation = null)
    {
        lock (_host.Gate)
        {
            var result = Admit(run, bytes, resource, kind, generation);
            if (result != Admission.Accepted) _rejected++;
            return result;
        }
    }

    /// <summary>Pause a producer until its input is accepted. A full host writer budget is an
    /// explicit refusal. Cancellation only withdraws an input that has not been accepted.</summary>
    public ValueTask<Admission> PostAsync(Func<RegionTurn, ValueTask> run, int bytes = 1, Guid resource = default,
        RegionInput kind = RegionInput.Command, long? generation = null, CancellationToken cancellationToken = default)
    {
        lock (_host.Gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = Admit(run, bytes, resource, kind, generation);
            if (result == Admission.Full && kind != RegionInput.Telemetry &&
                _host.TryWait(this, run, bytes, resource, kind, cancellationToken, out var waiting)) return waiting;
            if (result != Admission.Accepted) _rejected++;
            return new(result);
        }
    }

    internal Admission Admit(Func<RegionTurn, ValueTask> run, int bytes, Guid resource, RegionInput kind, long? generation)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (kind is RegionInput.Timer or RegionInput.Completion || !Enum.IsDefined(kind))
            throw new ArgumentOutOfRangeException(nameof(kind));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        if (Failure != null) return Admission.Faulted;
        if (_host.Stopping) return Admission.Stopped;
        if (generation.HasValue && generation != Key.Generation) return Admission.Stale;
        if (kind == RegionInput.Disconnect)
        {
            if (bytes != 1) return Admission.TooLarge;
            if (_disconnects >= Limits.MaxDisconnects) return Admission.Full;
            _disconnects++;
        }
        else
        {
            if (bytes > Limits.MaxBytes || bytes > Limits.HostBytes || bytes > Limits.MaxBatchBytes)
                return Admission.TooLarge;
            if (!HasRoom(bytes) || _host.Items >= Limits.HostItems ||
                bytes > Limits.HostBytes - _host.Bytes || _host.OlderWriterWaiting(this))
                return Admission.Full;
            // Keep at least half the normal capacity free of replaceable telemetry.
            if (kind == RegionInput.Telemetry && (_items >= Limits.MaxItems / 2 || _host.Items >= Limits.HostItems / 2 ||
                bytes > Limits.MaxBytes / 2 - _bytes || bytes > Limits.HostBytes / 2 - _host.Bytes)) return Admission.Full;
            _host.Items++;
            _host.Bytes += bytes;
            _peakItems = Math.Max(_peakItems, ++_items);
            _peakBytes = Math.Max(_peakBytes, _bytes += bytes);
        }
        Enqueue(kind, resource, bytes, run);
        return Admission.Accepted;
    }

    internal bool HasRoom(int bytes) => _items < Limits.MaxItems && bytes <= Limits.MaxBytes - _bytes;

    internal LinkedListNode<RegionWork> Enqueue(RegionInput kind, Guid resource, int bytes,
        Func<RegionTurn, ValueTask> run, RegionTimer? alarm = null)
    {
        var now = _host.Now;
        var job = new RegionWork(++_sequence, now, kind, resource, bytes, run, alarm, alarm?.Due);
        var node = _pending.AddLast(job);
        if (Runnable(job)) _host.Ready(this, alarm?.Due ?? now);
        return node;
    }

    private bool Reserved(Guid resource) =>
        resource != default && (_busy.ContainsKey(resource) || _aliases.Contains(resource));

    private bool Runnable(RegionWork work)
    {
        if (work.Kind == RegionInput.Completion) return true;
        if (work.Kind == RegionInput.Coordinated) return _busy.Count == 0;
        return !Reserved(work.Resource);
    }

    internal LinkedListNode<RegionWork>? NextRunnable()
    {
        bool barrier = false;
        for (var node = _pending.First; node != null; node = node.Next)
        {
            var work = node.Value;
            if (work.Kind is RegionInput.Completion or RegionInput.Timer) return node;
            if (barrier) continue;
            if (Runnable(work)) return node;
            // A control request may change several sessions. Do not start a later write,
            // disconnect or replacement connection until this earlier request runs.
            if (work.Kind == RegionInput.Coordinated) barrier = true;
        }
        return null;
    }

    internal async ValueTask RunBatchAsync()
    {
        var start = _host.Now;
        int available = Limits.MaxBatchBytes;
        for (int i = 0; i < Limits.MaxBatchItems; i++)
        {
            RegionWork work;
            RegionTurn turn;
            lock (_host.Gate)
            {
                if (i == 0) _batches++;
                else if (_host.Now - start >= Limits.MaxBatchTime) return;
                var node = NextRunnable();
                if (node == null || node.Value.Bytes > available) return;
                work = node.Value;
                available -= work.Bytes;
                _pending.Remove(node);
                if (work.Alarm != null) work.Alarm.Queued = null;
                _peakConcurrency = Math.Max(_peakConcurrency, ++_executing);
                _active = turn = new RegionTurn(this, work, _processed + 1, _host.Now, _host.Clock.GetUtcNow());
            }

            Exception? failure = null;
            try
            {
                await work.Run(turn).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                failure = error;
                throw;
            }
            finally
            {
                lock (_host.Gate)
                {
                    // Closing admission and returning this slot are one transition. A parked
                    // producer must never be told that a failed writer accepted its request.
                    if (failure != null) Failure = failure;
                    else _processed++;
                    _executing--;
                    _active = null;
                    Release(work);
                }
            }
        }
    }

    private void Release(RegionWork work)
    {
        switch (work.Kind)
        {
            case RegionInput.Timer:
                _host.TimerCompleted(work.Alarm!);
                return;
            case RegionInput.Completion:
                ReleaseReservation(work.Resource, work.Bytes);
                return;
            case RegionInput.Disconnect:
                _disconnects--;
                break;
            default:
                _items--;
                _bytes -= work.Bytes;
                _host.Items--;
                _host.Bytes -= work.Bytes;
                break;
        }
        _host.ResumeWriters();
    }

    internal Admission StartIo<T>(RegionTurn turn, Guid resource, int bytes, Func<Task<T>> execute,
        Action<RegionTurn, IoResult<T>> complete, Guid alias)
    {
        ArgumentNullException.ThrowIfNull(execute);
        ArgumentNullException.ThrowIfNull(complete);
        if (resource == Guid.Empty) throw new ArgumentException("An I/O operation needs a conflict key.", nameof(resource));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        lock (_host.Gate)
        {
            if (_active != turn) return Admission.Stale;
            if (Reserved(resource) || Reserved(alias)) return Admission.Conflict;
            if (bytes > Limits.CompletionBytes || bytes > Limits.MaxBatchBytes) return Admission.TooLarge;
            if (_busy.Count >= Limits.MaxCompletions || bytes > Limits.CompletionBytes - _reservedBytes) return Admission.Full;
            _busy.Add(resource, alias);
            if (alias != default) _aliases.Add(alias);
            _reservedBytes += bytes;
            _host.Reserve();
        }
        // Even a synchronous prefix of the database driver must run off the game worker.
        _ = Task.Run(async () =>
        {
            IoResult<T> result;
            try { result = new(await execute().ConfigureAwait(false), null); }
            catch (Exception ex) { result = new(default, ex); }
            lock (_host.Gate)
            {
                if (Failure != null)
                {
                    Abandoned++;
                    ReleaseReservation(resource, bytes);
                    return;
                }
                Enqueue(RegionInput.Completion, resource, bytes, next =>
                {
                    complete(next, result);
                    return ValueTask.CompletedTask;
                });
            }
        });
        return Admission.Accepted;
    }

    private void ReleaseReservation(Guid resource, int bytes)
    {
        if (_busy.Remove(resource, out var alias) && alias != default) _aliases.Remove(alias);
        _reservedBytes -= bytes;
        _host.Release();
    }

    internal void Fail(Exception error)
    {
        Failure = error;
        Abandoned += 1 + _pending.Count;
        foreach (var timer in Timers.ToArray()) _host.Cancel(timer);
        foreach (var work in _pending) Release(work);
        _pending.Clear();
        _host.ResumeWriters();
        _fault.TrySetResult(error);
    }
}
