namespace FourOpen.Admin.Client;

public interface IConnectionDiagnostics
{
    ConnectionReport ReadConnection();
    void RetryNow();
}

public enum TokenStatus { External, Valid, Refreshing, Waiting, Rejected }
public enum LinkEvent
{
    Connected, Interrupted, NoResponse, SocketClosed, TransportFailure,
    Retrying, Restored, NetworkDown, NetworkChanged, Wake, Manual, Renewed, RenewalFailed, Rotated
}
public readonly record struct LinkEntry(DateTimeOffset At, LinkEvent Kind, int Attempt);
public readonly record struct LatencyPoint(DateTimeOffset At, double Milliseconds, bool Gap);

// Only timings, counts and predefined event codes can enter a diagnostic export.
public sealed record ConnectionReport(DateTimeOffset At, DateTimeOffset ConnectedSince, bool NetworkAvailable,
    int Attempt, DateTimeOffset? NextAttempt, TimeSpan Outage, int Interruptions, TimeSpan TotalOutage,
    LinkEvent? LastFailure, TokenStatus Token, DateTimeOffset? Expires, LatencyPoint[] Latencies, LinkEntry[] Events);

internal sealed class ConnectionHealth(TimeProvider clock)
{
    private readonly Queue<LinkEntry> _events = new();
    private readonly Queue<LatencyPoint> _samples = new();
    private DateTimeOffset _connected = clock.GetUtcNow();
    private DateTimeOffset? _down, _retry, _expires;
    private TimeSpan _total;
    private int _attempt, _count;
    private bool _network = true, _gap = true;
    private TokenStatus _token;
    private LinkEvent? _failure;
    private DateTimeOffset? _missed;

    internal static TimeSpan Delay(int attempt, TimeSpan elapsed) =>
        TimeSpan.FromMilliseconds((elapsed.TotalSeconds switch
        {
            >= 300 => 30000,
            >= 60 => 15000,
            >= 10 => 5000,
            _ => 500 << Math.Min(attempt, 3)
        }) + Random.Shared.Next(250));

    internal static bool Woke(DateTimeOffset previous, DateTimeOffset now) => now - previous >= TimeSpan.FromSeconds(5);

    internal void Record(LinkEvent kind)
    {
        if (_events.Count >= 128) _events.Dequeue();
        _events.Enqueue(new(clock.GetUtcNow(), kind, _attempt));
    }

    internal void Network(bool available)
    {
        _network = available;
        Record(available ? LinkEvent.NetworkChanged : LinkEvent.NetworkDown);
    }

    internal void Token(TokenStatus state, DateTimeOffset? expires = null)
    {
        _token = state;
        if (expires != null) _expires = expires;
    }

    internal void Interrupted(LinkEvent reason)
    {
        if (_down != null) return;
        _count++;
        _down = clock.GetUtcNow();
        _failure = reason;
        Record(reason);
    }

    internal void Opened()
    {
        _network = true;
        _connected = clock.GetUtcNow();
        if (_down is { } since) _total += Positive(_connected - since);
        Record(_down != null ? LinkEvent.Restored : _events.Count == 0 ? LinkEvent.Connected : LinkEvent.Rotated);
        _attempt = 0;
        _gap = true;
        _down = _missed = _retry = null;
    }

    internal void Waiting(TimeSpan delay) => _retry = clock.GetUtcNow() + delay;
    internal void Trying()
    {
        _retry = null;
        _attempt++;
        Record(LinkEvent.Retrying);
    }

    internal bool Missed()
    {
        var now = clock.GetUtcNow();
        _missed ??= now;
        return now - _missed >= TimeSpan.FromSeconds(25);
    }

    internal void Responded(TimeSpan elapsed)
    {
        var now = clock.GetUtcNow();
        while (_samples.Count >= 640) _samples.Dequeue();
        _samples.Enqueue(new(now, Math.Round(elapsed.TotalMilliseconds, 1), _gap || _missed != null));
        _gap = false;
        _missed = null;
    }

    private static TimeSpan Positive(TimeSpan span) => span < TimeSpan.Zero ? TimeSpan.Zero : span;
    internal ConnectionReport Report()
    {
        var now = clock.GetUtcNow();
        var down = _down.HasValue ? Positive(now - _down.Value) : TimeSpan.Zero;
        while (_samples.TryPeek(out var first) && now - first.At > TimeSpan.FromMinutes(30)) _samples.Dequeue();
        return new(now, _connected, _network, _attempt, _retry, down, _count, _total + down, _failure,
            _token, _expires, _samples.ToArray(), _events.ToArray());
    }
}
