using FourOpen.Orchestrator.Contracts.V2;
using FourOpen.Orchestrator.Protocol;

namespace FourOpen.Admin.Client;

public enum ServiceIssueCode
{
    Disconnected, Timeout, ConnectedWhileStopped, Cycle, UnverifiedProcess, MissingDependency,
    Conflict, Dependency, PlayerMismatch, RestartNotSaved, ContainerStopped, WorldRestartDisabled,
    ProcessStopped, OptionalDependency, RegistrationMissing, AgentUnavailable, AgentStopped
}

public readonly record struct ServiceProblem(ServiceIssueCode Code, uint? RelatedServiceId = null)
{
    public int Priority => Code switch
    {
        ServiceIssueCode.AgentUnavailable => -1,
        ServiceIssueCode.Disconnected => 0,
        ServiceIssueCode.Timeout => 1,
        ServiceIssueCode.ConnectedWhileStopped => 2,
        ServiceIssueCode.Cycle or ServiceIssueCode.UnverifiedProcess or ServiceIssueCode.MissingDependency
            or ServiceIssueCode.Conflict or ServiceIssueCode.Dependency or ServiceIssueCode.RegistrationMissing => 3,
        ServiceIssueCode.PlayerMismatch => 4,
        ServiceIssueCode.RestartNotSaved => 5,
        ServiceIssueCode.OptionalDependency => 7,
        _ => 6
    };
}

public static class ServiceIssueEvaluator
{
    public static IEnumerable<ServiceProblem> Evaluate(MonitoringFrame frame, Service service, ServiceHealth health)
    {
        if (frame.Source != MonitoringSource.Live) yield break;
        if (ServiceBinding.Resolve(service).Source == ProcessSource.Agent)
        {
            var observation = frame.AgentFor(service);
            if (observation is not { Link: AgentLink.Live, Process: not AgentProcess.Unknown })
                yield return new(ServiceIssueCode.AgentUnavailable);
            else if (observation.Process == AgentProcess.Stopped && service.LinkState != "Connected")
            {
                if (service.Automation?.Maintenance == true) yield break;
                yield return new(ServiceIssueCode.AgentStopped);
            }
        }
        var advice = frame.Advice.GetValueOrDefault(service.Id);
        if (service.RestartPersisted == false || advice?.Reason == PolicyReason.RestartNotSaved)
            yield return new(ServiceIssueCode.RestartNotSaved);
        if (advice?.Reason == PolicyReason.InProgress) yield break;
        if (health.Process == ServiceStatus.Stopped && service.LinkState == "Connected")
            yield return new(ServiceIssueCode.ConnectedWhileStopped);
        if (health.Process is ServiceStatus.Running or ServiceStatus.Unmanaged)
        {
            if (health.Response == ServiceResponse.Disconnected) yield return new(ServiceIssueCode.Disconnected);
            if (health.Response == ServiceResponse.Timeout) yield return new(ServiceIssueCode.Timeout);
        }

        // Advisory rules may explain a pause but cannot prove that connectivity is healthy.
        if (advice?.Reason is PolicyReason.Maintenance or PolicyReason.Cooldown) yield break;
        if (advice?.Reason == PolicyReason.Cycle) yield return new(ServiceIssueCode.Cycle);
        if (advice?.Reason == PolicyReason.UnverifiedProcess) yield return new(ServiceIssueCode.UnverifiedProcess);
        bool monitorMap = service.TypeId == Proto.SVRGRP_MAPSVR && health.Response == ServiceResponse.Healthy &&
            health.Process is ServiceStatus.Running or ServiceStatus.Unmanaged;
        // Only infer a target in a single-World group without a configured registration rule.
        if (monitorMap && advice?.Checks.Any(c => c.Kind == DependencyKind.RequiresRegistration) != true)
        {
            var worlds = frame.Services.Values.Where(s => s.GroupId == service.GroupId &&
                s.TypeId == Proto.SVRGRP_WORLDSVR).Take(2).ToArray();
            if (worlds.Length == 1 && MapRegistration.Read(frame, service, worlds[0]).State == CheckState.Unmet)
                yield return new(ServiceIssueCode.RegistrationMissing, worlds[0].Id);
        }
        foreach (var check in advice?.Checks ?? [])
        {
            if (check.Kind is DependencyKind.StopWith or DependencyKind.WorldRestart ||
                check.State is not (CheckState.Unmet or CheckState.Missing or CheckState.Cycle)) continue;
            if (check is { Kind: DependencyKind.RequiresRegistration, State: CheckState.Unmet })
            {
                if (monitorMap && frame.Services.TryGetValue(check.TargetId, out var world) &&
                    MapRegistration.Read(frame, service, world).State == CheckState.Unmet)
                    yield return new(ServiceIssueCode.RegistrationMissing, world.Id);
                continue;
            }
            var code = check.Kind switch
            {
                DependencyKind.Wants => ServiceIssueCode.OptionalDependency,
                _ when check.State == CheckState.Missing => ServiceIssueCode.MissingDependency,
                DependencyKind.ConflictsWith => ServiceIssueCode.Conflict,
                _ => ServiceIssueCode.Dependency
            };
            yield return new(code, check.TargetId);
        }

        // An agent reports its own stop and recovery policy. Local AutoStart does not apply.
        if (health.Process != ServiceStatus.Stopped || service.LinkState == "Connected" ||
            ServiceBinding.Resolve(service).Source == ProcessSource.Agent) yield break;
        if (ServiceBinding.Resolve(service).Source == ProcessSource.Docker) yield return new(ServiceIssueCode.ContainerStopped);
        else if (advice?.Recommendation is not (Recommendation.Wait or Recommendation.WouldStart))
        {
            if (advice?.Reason == PolicyReason.WorldRestartDisabled) yield return new(ServiceIssueCode.WorldRestartDisabled);
            else if (service.RestartEnabled != false) yield return new(ServiceIssueCode.ProcessStopped);
        }
    }
}
