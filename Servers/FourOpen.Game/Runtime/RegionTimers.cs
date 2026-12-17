namespace FourOpen.Game.Runtime;

internal sealed class RegionTimer(RegionRuntime host, RegionLoop loop, long order, TimeSpan due,
    TimeSpan? period, Func<RegionTurn, ValueTask> run) : IDisposable
{
    internal readonly RegionLoop Loop = loop;
    internal readonly long Order = order;
    internal readonly Func<RegionTurn, ValueTask> Run = run;
    internal TimeSpan Due = due;
    internal readonly TimeSpan? Period = period;
    internal LinkedListNode<RegionWork>? Queued;
    public void Dispose() => host.Cancel(this);
}

public sealed partial class RegionRuntime
{
    private readonly ITimer? _alarm;
    private bool _timersClosed;
    private readonly SortedSet<RegionTimer> _deadlines = new(Comparer<RegionTimer>.Create(
        (a, b) => a.Due == b.Due ? a.Order.CompareTo(b.Order) : a.Due.CompareTo(b.Due)));

    internal IDisposable Schedule(RegionLoop region, TimeSpan delay, Func<RegionTurn, ValueTask> run, TimeSpan? period)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (delay < TimeSpan.Zero || period <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(delay));
        lock (Gate)
        {
            if (_timersClosed || region.Failure != null || region.Timers.Count >= Limits.MaxTimers)
                throw new InvalidOperationException("The region is closed or at its timer limit.");
            var timer = new RegionTimer(this, region, ++_order, Now + delay, period, run);
            region.Timers.Add(timer);
            _deadlines.Add(timer);
            if (_deadlines.Min == timer) Arm();
            return timer;
        }
    }

    /// <summary>Stamp all due timers in deadline order under the admission lock. Tests using
    /// manual time choose which of a packet and a pulse at the same instant is admitted first.</summary>
    public void Pulse()
    {
        lock (Gate)
        {
            if (_timersClosed) return;
            FireDue(Now);
            Arm();
        }
    }

    /// <summary>Keep already due turns while stopping future simulation ticks. The network
    /// can still deliver its last accepted packets and disconnects before the final drain.</summary>
    public void CompleteTimers()
    {
        lock (Gate)
        {
            if (_timersClosed) return;
            FireDue(Now);
            _timersClosed = true;
            _alarm?.Dispose();
            foreach (var timer in _deadlines) timer.Loop.Timers.Remove(timer);
            _deadlines.Clear();
        }
    }

    private void FireDue(TimeSpan now)
    {
        while (_deadlines.Min is { } timer && timer.Due <= now)
        {
            _deadlines.Remove(timer);
            timer.Queued = timer.Loop.Enqueue(RegionInput.Timer, default, 1, timer.Run, timer);
        }
    }

    private void Arm()
    {
        if (_alarm == null || _timersClosed) return;
        var delay = _deadlines.Min is { } first
            ? TimeSpan.FromMilliseconds(Math.Clamp(Math.Ceiling((first.Due - Now).TotalMilliseconds), 0, int.MaxValue))
            : Timeout.InfiniteTimeSpan;
        _alarm.Change(delay, Timeout.InfiniteTimeSpan);
    }

    internal void Cancel(RegionTimer timer)
    {
        lock (Gate)
        {
            if (!timer.Loop.Timers.Remove(timer)) return;
            if (timer.Queued is { List: { } list } node) list.Remove(node);
            timer.Queued = null;
            if (_deadlines.Remove(timer)) Arm();
        }
    }

    internal void TimerCompleted(RegionTimer timer)
    {
        if (_timersClosed || timer.Period is not { } period || !timer.Loop.Timers.Contains(timer))
        {
            timer.Loop.Timers.Remove(timer);
            return;
        }
        // Keep the original phase, skip missed intervals and never queue a second copy.
        long now = Now.Ticks;
        long remaining = period.Ticks - (now - timer.Due.Ticks) % period.Ticks;
        timer.Due = TimeSpan.FromTicks(checked(now + remaining));
        _deadlines.Add(timer);
        if (_deadlines.Min == timer) Arm();
    }
}
