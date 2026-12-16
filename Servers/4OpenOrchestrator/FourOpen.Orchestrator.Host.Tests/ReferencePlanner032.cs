using FourOpen.Orchestrator.Contracts.V2;
using FourOpen.Orchestrator.Protocol;
using FourOpen.Orchestrator.Core.Control;
using FourOpen.Orchestrator.Core.Ops;

namespace FourOpen.Orchestrator.Host.Tests;

// Frozen 0.3.2 reference for parity tests with synthetic services only.
// No execution path, production registration or real process controller.
internal static class ReferencePlanner032
{
    internal static ServiceActionPlan? Capture(ControlService worker, IServiceController processes,
        Guid epoch, AutoStartSetting? setting, ServiceActionQuery query, DateTimeOffset now, out string error,
        DockerControl? docker = null)
    {
        error = "MonitoringStale";
        if (setting == null || !OperationImpact.IsFresh(worker.LastMonitorCycle, now)) return null;
        var target = worker.State.FindService(query.ServiceId);
        bool global = query.Action == "AutoStart";
        error = "ServiceUnavailable";
        if (!global && target == null) return null;
        var targetContainer = global ? null : docker?.Read(target!);
        if (!global && !ServiceBindings.For(target!, targetContainer).Supports(query.Action))
        {
            error = "NotManaged";
            return null;
        }
        bool group = query.Action == "Stop" && target!.IsWorld && target.Process != null;
        var members = worker.State.Services.Values.Where(s => global || s == target ||
            group && s.Process != null && s.Group.GroupId == target!.Group.GroupId).OrderBy(s => s.Id).ToArray();
        error = "Busy";
        if (members.Any(worker.ProcessBusy)) return null;
        var targets = members.Select(s =>
        {
            bool measured = s.Conn != null && s.SampleGeneration == s.LinkGeneration &&
                s.ReceivedAt is { } time && OperationImpact.IsFresh(time, now);
            var container = !global && s == target ? targetContainer : docker?.Read(s);
            var activity = ServiceActivities.For(s);
            return new ServiceActionTarget(s.Id, s.Name, s.Group.GroupId, container?.Status ?? processes.GetStatus(s) ?? s.Status,
                s.Process != null, s.ManagerControl, s.RestartPersisted, s.Conn != null, s.LinkGeneration,
                s.Lifecycle, container == null ? processes.GetProcessIdentity(s) : container.Identity, measured && activity == ServiceActivity.Players ? s.Users : null,
                measured ? s.ReceivedAt : null)
            {
                Container = container?.Name, Activity = activity,
                Connections = measured && activity == ServiceActivity.Connections ? s.Sessions : null
            };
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

    internal static bool Matches(ServiceActionPlan expected, ServiceActionPlan? current)
    {
        static ServiceActionTarget Guard(ServiceActionTarget t) => t with { Users = null, Connections = null, MeasuredAtUtc = null };
        return current != null && current.Action == expected.Action && current.ServiceId == expected.ServiceId &&
            current.ServerEpoch == expected.ServerEpoch && current.AutoStart == expected.AutoStart &&
            current.WholeGroup == expected.WholeGroup && current.StopTimeoutSeconds == expected.StopTimeoutSeconds &&
            current.Targets.Select(Guard).SequenceEqual(expected.Targets.Select(Guard)) &&
            !expected.Targets.Zip(current.Targets).Any(pair =>
                OperationImpact.RequiresNewPreview(expected.Action, OperationImpact.Count(pair.First), OperationImpact.Count(pair.Second)));
    }
}
