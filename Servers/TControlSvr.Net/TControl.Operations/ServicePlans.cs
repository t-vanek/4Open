using TControl.Protocol;
using TControl.Server.Control;
using TControl.Server.Ops;

namespace TControl.Host;

// All access to ServiceInstance, including final comparison and initiation of the effect,
// runs inside one ControlMailbox callback. No captured mutable service escapes the worker.
internal static class ServicePlans
{
    internal static ServiceActionPlan? Capture(ControlService worker, IServiceController processes,
        Guid epoch, AutoStartSetting? setting, ServiceActionQuery query, DateTimeOffset now, out string error,
        DockerControl? docker = null)
    {
        error = "MonitoringStale";
        if (setting == null || !Fresh(worker.LastMonitorCycle, now)) return null;
        var target = worker.State.FindService(query.ServiceId);
        bool global = query.Action == "AutoStart";
        error = "ServiceUnavailable";
        if (!global && target == null) return null;
        bool group = query.Action == "Stop" && target!.IsWorld && target.Process != null;
        var members = worker.State.Services.Values.Where(s => global || s == target ||
            group && s.Process != null && s.Group.GroupId == target!.Group.GroupId).OrderBy(s => s.Id).ToArray();
        error = "Busy";
        if (members.Any(worker.ProcessBusy)) return null;
        var targets = members.Select(s =>
        {
            bool measured = s.Conn != null && s.SampleGeneration == s.LinkGeneration &&
                s.ReceivedAt is { } time && Fresh(time, now);
            var container = docker?.Read(s);
            return new ServiceActionTarget(s.Id, s.Name, s.Group.GroupId, container?.Status ?? processes.GetStatus(s) ?? s.Status,
                s.Process != null, s.ManagerControl, s.RestartPersisted, s.Conn != null, s.LinkGeneration,
                s.Lifecycle, container?.Identity ?? processes.GetProcessIdentity(s), measured ? s.Users : null, measured ? s.ReceivedAt : null)
                { Container = container?.Name };
        }).ToArray();
        if (!global)
        {
            var t = targets.Single(t => t.ServiceId == query.ServiceId);
            // The supervisor restores group suppression from World on startup.
            // Avoid reporting a durable enable that would immediately be undone on restart.
            bool suppressed = (query.Action == "Start" || query.Action == "RestartPolicy" && query.Enabled == true)
                && !target!.IsWorld && worker.State.Services.Values.Any(s => s.IsWorld && s.Group.GroupId == t.GroupId
                    && s.Process != null && !s.ManagerControl);
            error = query.Action switch
            {
                "Reconnect" => t.Connected && t.LinkGeneration > 0 ? "" : "NoConnection",
                "Restart" when t.Container == null => "NotManaged",
                "RestartPolicy" when t.Container != null => "NotManaged",
                _ when t.Container != null && t.ProcessIdentity == null => "UnverifiedProcess",
                _ when t.Container == null && !t.Managed => "NotManaged",
                _ when suppressed => "WorldRestartDisabled",
                "Start" when t.StatusCode != Proto.SvcStopped || t.Connected => "NotStopped",
                "Stop" or "Restart" when t.StatusCode != Proto.SvcRunning || t.ProcessIdentity == null => "UnverifiedProcess",
                "RestartPolicy" when t.RestartEnabled == query.Enabled && t.RestartPersisted => "Unchanged",
                _ => ""
            };
            if (error.Length != 0) return null;
        }
        return new(Guid.NewGuid(), epoch, now.AddSeconds(30), query.ServiceId, query.Action, query.Enabled,
            setting, group, targets, query.Action is "Stop" or "Restart" ? target!.Process?.StopTimeoutSeconds ?? 45 : 0);
    }

    private static bool Fresh(DateTimeOffset sample, DateTimeOffset now) =>
        sample <= now && now - sample <= TimeSpan.FromSeconds(5);

    internal static bool Matches(ServiceActionPlan expected, ServiceActionPlan? current)
    {
        static ServiceActionTarget Guard(ServiceActionTarget t) => t with { Users = null, MeasuredAtUtc = null };
        return current != null && current.ServerEpoch == expected.ServerEpoch && current.AutoStart == expected.AutoStart &&
            current.WholeGroup == expected.WholeGroup && current.StopTimeoutSeconds == expected.StopTimeoutSeconds &&
            current.Targets.Select(Guard).SequenceEqual(expected.Targets.Select(Guard));
    }

    internal static bool Conflicts(ServiceActionPlan a, ServiceActionPlan b) =>
        a.ServiceId == 0 || b.ServiceId == 0 || a.ServiceId == b.ServiceId ||
        (a.WholeGroup || b.WholeGroup) && a.Targets[0].GroupId == b.Targets[0].GroupId;

    internal static TimeSpan ExecutionTimeout(ServiceActionPlan plan) =>
        TimeSpan.FromSeconds(Math.Clamp(plan.StopTimeoutSeconds, 0, 600) + 30);

    internal static async Task<ServiceActionStep[]> Begin(ControlService worker, ServiceActionPlan plan,
        DockerControl? docker = null, CancellationToken token = default)
    {
        var id = plan.ServiceId;
        if (plan.Action == "Reconnect") return [new(id, "Disconnect", worker.Reconnect(id), null)];
        if (plan.Targets.Any(t => t.ServiceId == id && t.Container != null))
            return await (docker ?? throw new InvalidOperationException()).Apply(plan, token);
        if (plan.Action == "Restart") throw new InvalidOperationException();
        var service = worker.State.FindService(id)!;
        if (plan.Action == "RestartPolicy")
        {
            bool changed = worker.ChangeRestart(service, plan.Enabled!.Value);
            return [new(id, plan.Enabled.Value ? "EnableRestart" : "DisableRestart", changed,
                changed ? service.RestartPersisted : null)];
        }
        bool start = plan.Action == "Start";
        var effect = await worker.ExecuteProcess(service, start, plan.Targets.Single(t => t.ServiceId == id).ProcessIdentity);
        return [new(id, plan.Action, effect.Success, null), .. effect.Writes.Select(w =>
            new ServiceActionStep(w.ServiceId, start ? "EnableRestart" : "DisableRestart", true, w.Persisted))];
    }
}
