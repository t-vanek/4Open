using System.Collections.Immutable;
using FourOpen.Orchestrator.Planning;
using FourOpen.Orchestrator.Protocol;
using FourOpen.Orchestrator.Core.Control;
using FourOpen.Orchestrator.Core.Ops;

namespace FourOpen.Orchestrator.Host;

public static class ServiceBindings
{
    public static ServiceBinding For(ServiceInstance service, DockerControl.Observation? container, Guid? node = null) =>
        service.ObservationOnly ? ServiceBinding.Observer(node) :
        service.Process != null ? ServiceBinding.Local :
        container != null ? ServiceBinding.Docker : ServiceBinding.Monitor;
}

public static class ServiceActivities
{
    public static ServiceActivity For(ServiceInstance service) => service.SvrType.Type switch
    {
        Proto.SVRGRP_LOGINSVR or Proto.SVRGRP_PATCHSVR => ServiceActivity.Connections,
        Proto.SVRGRP_LOG => ServiceActivity.LogEvents,
        _ => ServiceActivity.Players
    };
}

// A detached preview can cross the mailbox boundary. A ServiceInstance never does.
internal readonly record struct PlanCapture(PlanningSnapshot? Snapshot, string Error)
{
    internal PlanResult Decide(Guid planId) =>
        Snapshot == null ? PlanResult.Deny(Error) : ServicePlanner.Decide(Snapshot, planId);
}

internal sealed class ServicePlanReader(IServiceController processes, DockerControl? docker)
{
    internal PlanCapture Read(ControlService worker, Guid epoch, AutoStartSetting? setting,
        ServiceActionQuery query, DateTimeOffset now)
    {
        var request = new PlanRequest(epoch, setting, query, now, worker.LastMonitorCycle);
        var target = query.Action == "AutoStart" ? null : worker.State.FindService(query.ServiceId);
        var container = target == null ? null : docker?.Read(target);
        var binding = target == null ? null : ServiceBindings.For(target, container);
        var topology = worker.State.Services.Values.Select(s =>
            new Member(s.Id, s.Group.GroupId, s.IsWorld, s.Process != null, s.ManagerControl)).ToImmutableArray();
        var scope = ServicePlanner.Select(request, binding, topology, out var error);
        if (scope == null) return new(null, error);
        var members = scope.Members.Select(id => worker.State.Services[id]).ToArray();
        if (members.Any(worker.ProcessBusy)) return new(null, "Busy");

        var readings = members.Select(s => Observe(s, s == target ? container : docker?.Read(s))).ToImmutableArray();
        return new(new(request, scope, readings, target?.Process?.StopTimeoutSeconds ?? 45), "");
    }

    private TargetReading Observe(ServiceInstance service, DockerControl.Observation? container)
    {
        var reading = container != null ? new ProcessReading(container.Status, container.Identity) :
            service.Process != null ? processes.ObserveProcess(service) : default;
        var status = reading.Status ?? service.Status;
        var target = new ServiceActionTarget(service.Id, service.Name, service.Group.GroupId, status,
            service.Process != null, service.ManagerControl, service.RestartPersisted, service.Conn != null,
            service.LinkGeneration, service.Lifecycle, reading.Identity, null, null)
        {
            Container = container?.Name, Activity = ServiceActivities.For(service)
        };
        var condition = status switch
        {
            Proto.SvcStopped => ProcessCondition.Stopped,
            Proto.SvcRunning => ProcessCondition.Running,
            _ => ProcessCondition.Other
        };
        return new(target, condition, service.SampleGeneration, service.ReceivedAt, service.Users, service.Sessions);
    }
}
