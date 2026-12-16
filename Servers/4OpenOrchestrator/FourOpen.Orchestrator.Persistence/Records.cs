using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace FourOpen.Orchestrator.Host;

public sealed class Factor
{
    public Guid OperatorId { get; set; }
    public required string ProtectedKey { get; set; }
    public long LastStep { get; set; } = -1;
}

public sealed class Dispatch
{
    public Guid OperatorId { get; set; }
    public Guid OperationId { get; set; }
    public Guid Stamp { get; set; }
    public int Role { get; set; }
    public long ServiceId { get; set; }
    public required string Action { get; set; }
    public bool Started { get; set; }
    public long EnqueuedUtc { get; set; } = DateTime.UtcNow.Ticks;
}

public sealed class AuditEntry
{
    private AuditEntry() { }
    public AuditEntry(Guid? actor, string action, string outcome, Guid? requestId = null, Guid? operationId = null)
        => (OperatorId, Action, Outcome, RequestId, OperationId) = (actor, action, outcome, requestId, operationId);
    public Guid Id { get; private set; } = Guid.NewGuid();
    public DateTime OccurredUtc { get; private set; } = DateTime.UtcNow;
    public Guid? OperatorId { get; private set; }
    public Guid? RequestId { get; private set; }
    public Guid? OperationId { get; private set; }
    public string Action { get; private set; } = "";
    public string Outcome { get; private set; } = "";
}

public sealed class AuditLog(IDbContextFactory<ControlDb> factory)
{
    public async Task Write(AuditEntry entry, CancellationToken token = default)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        db.Audit.Add(entry);
        await db.SaveChangesAsync(token);
    }
}

public static class ControlTelemetry
{
    public const string Name = "FourOpen.Orchestrator";
    public static readonly ActivitySource Source = new(Name);
    private static readonly Meter Meter = new(Name);
    public static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("tcontrol.request.duration", "ms");
    public static readonly Histogram<double> QueueWait = Meter.CreateHistogram<double>("tcontrol.service.queue", "ms");
    private static readonly Histogram<double> Phases = Meter.CreateHistogram<double>("tcontrol.service.phase", "ms");
    public static readonly Counter<long> Failures = Meter.CreateCounter<long>("orchestrator.failures");
    public static void Phase(string name, long start) => Phase(name, start, Activity.Current);
    public static void Phase(string name, long start, Activity? caller)
    {
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Phases.Record(ms, new KeyValuePair<string, object?>("phase", name));
        caller?.AddEvent(new ActivityEvent(name, tags: new ActivityTagsCollection { ["duration.ms"] = ms }));
    }

    public readonly struct Timer(string name) : IDisposable
    {
        private readonly long _start = Stopwatch.GetTimestamp();
        public void Dispose() => Phase(name, _start);
    }

    public static string Failure(Exception error, bool disconnected = false, bool timedOut = false)
    {
        string reason = error switch
        {
            _ when disconnected => "Disconnected",
            _ when timedOut => "Timeout",
            TimeoutException => "Timeout",
            OperationCanceledException => "Cancelled",
            System.Data.Common.DbException or DbUpdateException => "Database",
            IOException or HttpRequestException => "Transport",
            _ => "Handler"
        };
        Activity.Current?.SetTag("control.failure", reason);
        Failures.Add(1, new KeyValuePair<string, object?>("reason", reason));
        return reason;
    }
    public static readonly Counter<long> Requests = Meter.CreateCounter<long>("tcontrol.requests");
    public static readonly Counter<long> Recovery = Meter.CreateCounter<long>("tcontrol.recovery");
    public static readonly Counter<long> Coalesced = Meter.CreateCounter<long>("orchestrator.projection.coalesced");
    public static readonly Counter<long> DeliveryErrors = Meter.CreateCounter<long>("orchestrator.projection.delivery.errors");
    public static readonly Counter<long> RefreshErrors = Meter.CreateCounter<long>("tcontrol.projection.errors");
    public static readonly UpDownCounter<long> Connections = Meter.CreateUpDownCounter<long>("tcontrol.connections");
}
