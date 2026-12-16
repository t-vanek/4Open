using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Client;

/// <summary>All operations are serialized by the session gate. Only advancing telemetry resets freshness.</summary>
internal sealed class MonitoringCoordinator(TimeProvider clock)
{
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(5);
    private MonitoringFrame? _frame;
    private long _advanced, _clockAt, _baseline;
    private DateTimeOffset? _serverAt, _probeCycle;
    private bool _requiresSync;

    internal static Snapshot Merge(Snapshot current, Snapshot incoming)
    {
        if (incoming.Cursor.ServerEpoch != incoming.Latest.ServerEpoch)
            throw new InvalidDataException("Mixed snapshot epochs.");
        if (current.Cursor.ServerEpoch != incoming.Cursor.ServerEpoch) return incoming;
        var topology = incoming.Cursor.Sequence >= current.Cursor.Sequence ? incoming : current;
        var telemetry = incoming.Latest.SampleSequence > current.Latest.SampleSequence ? incoming.Latest : current.Latest;
        return topology with { Latest = telemetry };
    }

    internal void Publish(Snapshot snapshot, long generation)
    {
        var previous = _frame;
        var sample = snapshot.Latest;
        if (snapshot.Cursor.ServerEpoch != sample.ServerEpoch) throw new InvalidDataException("Mixed snapshot epochs.");
        if (previous == null || previous.Generation != generation || previous.Cursor.ServerEpoch != snapshot.Cursor.ServerEpoch)
        {
            _serverAt = _probeCycle = null;
            _baseline = sample.SampleSequence;
            _requiresSync = false;
            _advanced = clock.GetTimestamp();
        }
        else if (sample.SampleSequence > previous.SampleSequence) _advanced = clock.GetTimestamp();
        var captured = sample.CapturedAtUtc ?? (previous?.Generation == generation &&
            previous.Cursor.ServerEpoch == sample.ServerEpoch && sample.SampleSequence == previous.SampleSequence
                ? previous.CapturedAt : Now);
        _frame = MonitoringFrame.Create(snapshot, generation, captured);
    }

    private DateTimeOffset Now => _serverAt is { } time
        ? time + clock.GetElapsedTime(_clockAt) : _frame is { } frame
            ? frame.CapturedAt + clock.GetElapsedTime(_advanced) : clock.GetUtcNow();

    internal void Calibrate(Health health, long sent)
    {
        var received = clock.GetTimestamp();
        var elapsed = clock.GetElapsedTime(sent, received);
        if (_frame?.Cursor.ServerEpoch != health.ServerEpoch || elapsed >= StaleAfter) return;
        _serverAt = health.ServerTimeUtc + elapsed / 2;
        _clockAt = received;
        _probeCycle = health.LastMonitorCycleUtc;
    }

    internal void Invalidate()
    {
        _requiresSync = true;
        _baseline = _frame?.SampleSequence ?? 0;
    }

    internal void Synchronized() => _requiresSync = false;
    internal bool NeedsProbe => _serverAt == null || clock.GetElapsedTime(_clockAt) >= TimeSpan.FromSeconds(10);
    internal bool NeedsRefresh => _requiresSync;

    internal MonitoringFrame Read(bool connected)
    {
        var frame = _frame ?? throw new InvalidOperationException("No monitoring snapshot.");
        var now = Now;
        var cycle = frame.LastCycle ?? _probeCycle;
        bool Old(DateTimeOffset t) => now - t >= StaleAfter || t - now > TimeSpan.FromSeconds(1);
        // Older hosts only report the cycle via Probe. Do not compare a cached probe to every new tick.
        bool delayed = clock.GetElapsedTime(_advanced) >= StaleAfter || Old(frame.CapturedAt) ||
            (frame.LastCycle is { } tick ? Old(tick) :
                _probeCycle is { } last && _serverAt - last >= StaleAfter);
        if (connected && delayed && !_requiresSync) Invalidate();
        var source = !connected ? MonitoringSource.Offline :
            delayed || _requiresSync ? MonitoringSource.Delayed :
            _serverAt == null || frame.SampleSequence <= _baseline ? MonitoringSource.Synchronizing :
            MonitoringSource.Live;
        return frame with { Source = source, ServerNow = now, LastCycle = cycle };
    }
}
