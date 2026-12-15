using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace TControl.Host;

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
    public const string Name = "FourOpen.TControl";
    public static readonly ActivitySource Source = new(Name);
    private static readonly Meter Meter = new(Name);
    public static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("tcontrol.request.duration", "ms");
    public static readonly Histogram<double> QueueWait = Meter.CreateHistogram<double>("tcontrol.service.queue", "ms");
    private static readonly Histogram<double> Phases = Meter.CreateHistogram<double>("tcontrol.service.phase", "ms");
    public static void Phase(string name, long start) => Phases.Record(Stopwatch.GetElapsedTime(start).TotalMilliseconds, new KeyValuePair<string, object?>("phase", name));
    public static readonly Counter<long> Requests = Meter.CreateCounter<long>("tcontrol.requests");
    public static readonly Counter<long> Recovery = Meter.CreateCounter<long>("tcontrol.recovery");
    public static readonly Counter<long> RefreshErrors = Meter.CreateCounter<long>("tcontrol.projection.errors");
    public static readonly UpDownCounter<long> Connections = Meter.CreateUpDownCounter<long>("tcontrol.connections");
}
