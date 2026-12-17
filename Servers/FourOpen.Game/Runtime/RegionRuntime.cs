namespace FourOpen.Game.Runtime;

/// <summary>A bounded, local pool. The gate protects admissions, clocks and claims, never game
/// code or I/O. There is at most one ready token or one running batch per region.</summary>
public sealed partial class RegionRuntime : IAsyncDisposable
{
    internal readonly object Gate = new();
    internal readonly RegionLimits Limits;
    internal readonly TimeProvider Clock;
    private readonly long _origin;
    private readonly Dictionary<(EntitySpace, string), RegionLoop> _regions = new();
    private readonly PriorityQueue<RegionLoop, (long Deadline, long Order)> _ready = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly Task[] _workers;
    private long _order;
    private int _running, _peak, _reservations;
    internal int Items;
    internal long Bytes;
    internal bool Stopping { get; private set; }
    private bool _drained;
    private Task? _stop;

    public RegionRuntime(RegionLimits? limits = null, TimeProvider? timeProvider = null, bool automaticTimers = true)
    {
        Limits = limits ?? new RegionLimits();
        Limits.Validate();
        Clock = timeProvider ?? TimeProvider.System;
        _origin = Clock.GetTimestamp();
        StartUtc = Clock.GetUtcNow();
        if (automaticTimers)
            _alarm = Clock.CreateTimer(static o => ((RegionRuntime)o!).Pulse(), this,
                Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _workers = new Task[Limits.Workers];
        for (int i = 0; i < _workers.Length; i++) _workers[i] = Task.Run(WorkAsync);
    }

    public TimeSpan Now => Clock.GetElapsedTime(_origin);
    /// <summary>Epoch for monotonic local observations. Wall-clock events use RegionTurn.UtcNow.</summary>
    public DateTimeOffset StartUtc { get; }

    public HostStats Stats
    {
        get
        {
            lock (Gate) return new(Items, Bytes, _writers.Count, _waitingBytes,
                _reservations, _running, _peak, _regions.Count);
        }
    }

    public RegionLoop AddRegion(RegionKey key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key.Name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(key.Generation);
        lock (Gate)
        {
            if (Stopping || _regions.Count >= Limits.MaxRegions)
                throw new InvalidOperationException("The host is closed or at its region limit.");
            var region = new RegionLoop(this, key);
            if (!_regions.TryAdd((key.Scope, key.Name), region))
                throw new InvalidOperationException("The region already has a writer on this host.");
            return region;
        }
    }

    // Ordinary work ages from admission. Timers compete from their due date. After a
    // slice the region competes again from now, so a busy backlog cannot monopolise a worker.
    internal void Ready(RegionLoop region, TimeSpan priority)
    {
        if (region.Claimed) return;
        region.Claimed = true;
        _ready.Enqueue(region, (priority.Ticks, ++_order));
        _signal.Release();
    }

    private async Task WorkAsync()
    {
        while (true)
        {
            await _signal.WaitAsync().ConfigureAwait(false);
            RegionLoop region;
            lock (Gate)
            {
                if (_drained) return;
                region = _ready.Dequeue();
                _peak = Math.Max(_peak, ++_running);
            }
            try
            {
                await region.RunBatchAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                // A failed step cannot safely be retried. Quarantine this writer and surface
                // the failure both immediately and to the caller of the final drain.
                lock (Gate) region.Fail(error);
            }
            finally
            {
                lock (Gate)
                {
                    _running--;
                    region.Claimed = false;
                    if (region.NextRunnable() != null) Ready(region, Now);
                    CheckDrain();
                }
            }
        }
    }

    internal void Reserve() => _reservations++;
    internal void Release()
    {
        _reservations--;
        CheckDrain();
    }

    private void CheckDrain()
    {
        if (!Stopping || _drained || _running != 0 || _ready.Count != 0 || _reservations != 0) return;
        _drained = true;
        _signal.Release(_workers.Length);
    }

    /// <summary>Close admission, preserve already due timers, drain accepted commands and
    /// reserved completions. A caller timeout limits the wait, never cancels accepted work.</summary>
    public Task StopAsync()
    {
        lock (Gate)
        {
            if (_stop != null) return _stop;
            CompleteTimers();
            Stopping = true;
            ResumeWriters();
            CheckDrain();
            return _stop = FinishAsync();
        }
    }

    private async Task FinishAsync()
    {
        await Task.WhenAll(_workers).ConfigureAwait(false);
        _signal.Dispose();
        var errors = _regions.Values.Where(r => r.Failure != null)
            .Select(r => new InvalidOperationException($"Region {r.Key} stopped with {r.Abandoned} unconfirmed units.", r.Failure))
            .ToArray();
        if (errors.Length > 0) throw new AggregateException("The host did not drain cleanly.", errors);
    }

    public ValueTask DisposeAsync() => new(StopAsync());
}
