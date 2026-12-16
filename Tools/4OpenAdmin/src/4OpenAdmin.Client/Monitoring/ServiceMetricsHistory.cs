using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Client;

public readonly record struct MetricPoint(DateTimeOffset At, uint Users, uint Sessions, uint Ping, bool Gap)
{
    public long? Accepted { get; init; }
}

// One ring per service in the signed-in workspace. Keep at most one observation per five seconds.
public sealed class ServiceMetricsHistory
{
    private const int Capacity = 720;
    private readonly MetricPoint[] _buffer = new MetricPoint[Capacity];
    private int _next, _count;
    private long? _link;
    private bool _gap;
    public int Count => _count;

    public void Observe(MonitoringFrame frame, Service service, ServiceHealth health)
    {
        if (frame.Source != MonitoringSource.Live || health.Response != ServiceResponse.Healthy ||
            health.Process == ServiceStatus.Stopped || !frame.Samples.TryGetValue(service.Id, out var sample) ||
            sample.LinkGeneration != service.LinkGeneration)
        {
            _gap = true;
            return;
        }
        var previous = _buffer[(_next + Capacity - 1) % Capacity];
        if (_count != 0 && sample.ReceivedAt <= previous.At) return;
        var gap = _gap || service.LinkGeneration != _link || sample.ReceivedAt - previous.At > TimeSpan.FromSeconds(10);
        if (_count != 0 && sample.ReceivedAt - previous.At < TimeSpan.FromSeconds(5))
        {
            _gap = gap;
            return;
        }
        _buffer[_next] = new(sample.ReceivedAt, sample.Users, sample.Sessions, sample.PingMs, gap) { Accepted = sample.Log?.Accepted };
        _next = (_next + 1) % Capacity;
        _count = Math.Min(_count + 1, Capacity);
        _link = service.LinkGeneration;
        _gap = false;
    }

    public IEnumerable<MetricPoint> Since(DateTimeOffset start)
    {
        for (var i = _count; i > 0; --i)
        {
            var point = _buffer[(_next + Capacity - i) % Capacity];
            if (point.At >= start) yield return point;
        }
    }
}
