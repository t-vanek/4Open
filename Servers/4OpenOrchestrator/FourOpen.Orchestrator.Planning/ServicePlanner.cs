using System.Collections.Immutable;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Orchestrator.Planning;

internal sealed record PlanRequest(Guid Epoch, AutoStartSetting? Setting, ServiceActionQuery Query,
    DateTimeOffset Now, DateTimeOffset LastMonitorCycle);

internal readonly record struct Member(uint Id, byte Group, bool World, bool Local, bool RestartEnabled);

internal sealed record PlanScope(ImmutableArray<uint> Members, bool WholeGroup, bool RestartSuppressed);

internal enum ProcessCondition { Other, Stopped, Running }

// Target contains only immutable scalar values. Measurement validity is decided against
// the request time, not against the time at which a queued preview is eventually evaluated.
internal sealed record TargetReading(ServiceActionTarget Target, ProcessCondition Condition,
    long? SampleGeneration, DateTimeOffset? ReceivedAt, uint Users, uint Connections);

internal sealed record PlanningSnapshot(PlanRequest Request, PlanScope Scope,
    ImmutableArray<TargetReading> Readings, int StopTimeoutSeconds);

internal readonly record struct PlanResult(ServiceActionPlan? Plan, string Error)
{
    internal static PlanResult Deny(string error) => new(null, error);
}

// Both stages are deterministic. Selection precedes observation so a single Map preview
// does not inspect unrelated processes. No control worker, transport, clock or database here.
internal static class ServicePlanner
{
    internal static PlanScope? Select(PlanRequest request, ServiceBinding? binding,
        ImmutableArray<Member> topology, out string error)
    {
        error = "MonitoringStale";
        if (request.Setting == null || !OperationImpact.IsFresh(request.LastMonitorCycle, request.Now)) return null;
        var query = request.Query;
        var global = query.Action == "AutoStart";
        error = "ServiceUnavailable";
        if (!global && binding == null) return null;
        error = "NotManaged";
        if (!global && !binding!.Supports(query.Action)) return null;

        var primary = global ? default : topology.Single(m => m.Id == query.ServiceId);
        bool group = query.Action == "Stop" && primary.World && primary.Local;
        var ids = topology.Where(m => global || m.Id == query.ServiceId ||
            group && m.Local && m.Group == primary.Group).Select(m => m.Id).Order().ToImmutableArray();
        bool suppressed = (query.Action == "Start" || query.Action == "RestartPolicy" && query.Enabled == true)
            && !primary.World && topology.Any(m => m.World && m.Local && m.Group == primary.Group && !m.RestartEnabled);
        error = "";
        return new(ids, group, suppressed);
    }

    private static ServiceActionTarget WithImpact(TargetReading reading, DateTimeOffset now)
    {
        var t = reading.Target;
        if (!t.Connected || reading.SampleGeneration != t.LinkGeneration ||
            reading.ReceivedAt is not { } at || !OperationImpact.IsFresh(at, now)) return t;
        return t with
        {
            Users = t.Activity == ServiceActivity.Players ? reading.Users : null,
            Connections = t.Activity == ServiceActivity.Connections ? reading.Connections : null,
            MeasuredAtUtc = at
        };
    }

    internal static PlanResult Decide(PlanningSnapshot snapshot, Guid planId)
    {
        var request = snapshot.Request;
        var q = request.Query;
        if (snapshot.Readings.Length != snapshot.Scope.Members.Length ||
            !snapshot.Readings.Select(r => r.Target.ServiceId).SequenceEqual(snapshot.Scope.Members))
            return PlanResult.Deny("TargetChanged");

        if (q.Action != "AutoStart")
        {
            var primary = snapshot.Readings.Single(r => r.Target.ServiceId == q.ServiceId);
            var t = primary.Target;
            string? error = q.Action switch
            {
                "Reconnect" => t.Connected && t.LinkGeneration > 0 ? null : "NoConnection",
                _ when t.Container != null && t.ProcessIdentity == null => "UnverifiedProcess",
                _ when t.Container == null && !t.Managed => "NotManaged",
                _ when snapshot.Scope.RestartSuppressed => "WorldRestartDisabled",
                "Start" when primary.Condition != ProcessCondition.Stopped || t.Connected => "NotStopped",
                "Stop" or "Restart" when primary.Condition != ProcessCondition.Running ||
                    t.ProcessIdentity == null => "UnverifiedProcess",
                "RestartPolicy" when t.RestartEnabled == q.Enabled && t.RestartPersisted => "Unchanged",
                _ => null
            };
            if (error != null) return PlanResult.Deny(error);
        }

        return new(new(planId, request.Epoch, request.Now.AddSeconds(30), q.ServiceId, q.Action, q.Enabled,
            request.Setting!, snapshot.Scope.WholeGroup, snapshot.Readings.Select(r => WithImpact(r, request.Now)).ToArray(),
            q.Action is "Stop" or "Restart" ? snapshot.StopTimeoutSeconds : 0), "");
    }
}
