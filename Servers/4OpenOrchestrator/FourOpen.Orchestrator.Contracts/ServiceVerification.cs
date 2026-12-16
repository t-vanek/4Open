namespace FourOpen.Orchestrator.Contracts.V2;

public enum ServiceReadiness { Pending, Ready, Stopped, Degraded, Unverified, Failed, ProcessOnly }
public enum VerificationKind { Process, Response, Registration, Identity }
public enum VerificationState { Waiting, Confirmed, Missing, Unavailable, Changed }

public sealed record ServiceVerificationCheck(VerificationKind Kind, VerificationState State,
    uint ServiceId, string Name, DateTimeOffset? MeasuredUtc = null);
public sealed record ServiceVerificationResult(Guid OperationId, uint ServiceId, ServiceReadiness Readiness,
    ServiceVerificationCheck[] Checks, DateTimeOffset EvaluatedAt);

public sealed record ExpectedMap(uint Id, byte Number, string Name, Guid? Registration, long? PreviousGeneration);
public sealed record ServiceVerificationScope(uint? WorldId, Guid? WorldRegistration,
    long? WorldLink, ExpectedMap[] Maps, bool HasChannel);

// Pure rules shared by host verification and the client fallback. The scope is captured before dispatch.
public static class ServiceVerificationPolicy
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public static ServiceVerificationScope Capture(Service target, IEnumerable<Service> services,
        IReadOnlyDictionary<uint, ServiceSample> samples, DateTimeOffset now)
    {
        var group = services.Where(s => s.GroupId == target.GroupId).ToArray();
        var worlds = group.Where(s => s.TypeId == (byte)InstanceServiceKind.World).Take(2).ToArray();
        var world = target.TypeId == (byte)InstanceServiceKind.World ? target :
            target.TypeId == (byte)InstanceServiceKind.Map && worlds.Length == 1 ? worlds[0] : null;
        var reading = world == null ? null : samples.GetValueOrDefault(world.Id);
        // Even an old list on the same connection can disqualify an unchanged registration.
        // Only a fresh post-command list may confirm a new registration.
        var known = world != null && reading?.RegisteredMaps != null && reading.ReceivedAt <= now &&
            reading.ServiceId == world.Id && world.LinkGeneration > 0 && reading.LinkGeneration == world.LinkGeneration;
        ExpectedMap Map(Service s) => new(s.Id, s.InstanceId, s.Name, s.Binding?.RegisteredId,
            known ? reading!.RegisteredMaps!.FirstOrDefault(m => m.InstanceId == s.InstanceId)?.RegistrationGeneration : null);
        // Keep the original set, even if a Map later disappears from the inventory. Planned stops are excluded.
        ExpectedMap[] maps = (InstanceServiceKind)target.TypeId switch
        {
            InstanceServiceKind.Map => [Map(target)],
            InstanceServiceKind.World => group.Where(s => s.TypeId == (byte)InstanceServiceKind.Map &&
                s.StatusCode != 1 && s.Automation?.Maintenance != true).OrderBy(s => s.InstanceId).Select(Map).ToArray(),
            _ => []
        };
        return new(world?.Id, world?.Binding?.RegisteredId, world?.LinkGeneration, maps, target.LinkState != "NotConfigured");
    }

    public static ServiceVerificationResult Evaluate(Guid operationId, ServiceActionPlan plan,
        ServiceVerificationScope scope, DateTimeOffset issued, DateTimeOffset deadline, Guid? process,
        Guid epoch, IReadOnlyDictionary<uint, Service> services, IReadOnlyDictionary<uint, ServiceSample> samples,
        AgentObservation? observation, DateTimeOffset now)
    {
        var target = plan.Targets.Single(t => t.ServiceId == plan.ServiceId);
        var checks = new List<ServiceVerificationCheck>();
        var expired = now >= deadline;
        // The worker samples once per second. Allow that final tick to use its current report,
        // but never backfill a timed-out check from a later session.
        var cutoff = expired && now - deadline < TimeSpan.FromSeconds(1) ? now : deadline;
        ServiceVerificationResult Result(ServiceReadiness state) => new(operationId, target.ServiceId, state, [.. checks], now);
        ServiceVerificationResult Changed()
        {
            checks.Add(new(VerificationKind.Identity, VerificationState.Changed, target.ServiceId, target.Name));
            return Result(ServiceReadiness.Unverified);
        }
        ServiceVerificationResult Wait() => Result(expired ? ServiceReadiness.Unverified : ServiceReadiness.Pending);
        if (epoch != plan.ServerEpoch || !services.TryGetValue(target.ServiceId, out var service) ||
            service.GroupId != target.GroupId || service.Name != target.Name) return Changed();
        bool stop = plan.Action == "Stop";
        if (plan.Agent is { } agent)
        {
            var binding = service.Binding;
            if (binding?.NodeId != agent.NodeId || binding.RegisteredId is Guid reg && reg != target.Lifecycle ||
                binding.ProcessIdentity is Guid actual && actual != target.ProcessIdentity && actual != process)
                return Changed();
            var observed = observation?.LastReportUtc?.AddMilliseconds(-observation.SampleAgeMs);
            bool verified = process is Guid id && id != Guid.Empty && id != target.ProcessIdentity &&
                observation is { Link: AgentLink.Live } && observation.NodeId == agent.NodeId &&
                observation.ServiceId == target.ServiceId && observation.RegisteredId == target.Lifecycle &&
                observation.ControllableIdentity == id && binding.ProcessIdentity == id && binding.RegisteredId == target.Lifecycle &&
                observation.Process == (stop ? AgentProcess.Stopped : AgentProcess.Running) &&
                observed is { } at && at >= issued && at <= cutoff && at <= now && now - at < TimeSpan.FromSeconds(5);
            checks.Add(new(VerificationKind.Process, verified ? VerificationState.Confirmed : VerificationState.Waiting,
                target.ServiceId, target.Name, verified ? observed : null));
            if (!verified) return Wait();
            if (stop) return Result(ServiceReadiness.Stopped);
        }
        else if (stop)
        {
            bool stopped = service.StatusCode == 1 && service.LinkState != "Connected" && now <= cutoff;
            checks.Add(new(VerificationKind.Process, stopped ? VerificationState.Confirmed : VerificationState.Waiting,
                service.Id, target.Name, stopped ? now : null));
            return stopped ? Result(ServiceReadiness.Stopped) : Wait();
        }

        if (!scope.HasChannel)
        {
            checks.Add(new(VerificationKind.Response, VerificationState.Unavailable, service.Id, target.Name));
            return Result(plan.Agent == null ? ServiceReadiness.Unverified : ServiceReadiness.ProcessOnly);
        }
        var sample = samples.GetValueOrDefault(service.Id);
        var responded = service.LinkState == "Connected" && service.LinkGeneration > target.LinkGeneration &&
            sample != null && sample.ServiceId == service.Id && sample.LinkGeneration == service.LinkGeneration &&
            sample.ReceivedAt >= issued && sample.ReceivedAt <= cutoff && OperationImpact.IsFresh(sample.ReceivedAt, now) &&
            (service.ConnectedAtUtc == null || sample.ReceivedAt >= service.ConnectedAtUtc) &&
            (plan.Agent == null || sample.ReceivedAt - issued >= TimeSpan.FromMilliseconds(sample.PingMs));
        checks.Add(new(VerificationKind.Response, responded ? VerificationState.Confirmed : VerificationState.Waiting,
            service.Id, target.Name, responded ? sample!.ReceivedAt : null));
        if (!responded) return Wait();

        if (scope.Maps.Length == 0) return Result(ServiceReadiness.Ready);
        var world = scope.WorldId is uint key ? services.GetValueOrDefault(key) : null;
        if (world != null && (world.TypeId != (byte)InstanceServiceKind.World || world.GroupId != target.GroupId ||
            scope.WorldRegistration != null && world.Binding?.RegisteredId is Guid w && w != scope.WorldRegistration))
            return Changed();
        var list = world == null ? null : samples.GetValueOrDefault(world.Id);
        bool missing = false, unknown = false;
        foreach (var expected in scope.Maps)
        {
            var map = services.GetValueOrDefault(expected.Id);
            if (map != null && (map.TypeId != (byte)InstanceServiceKind.Map || map.GroupId != target.GroupId ||
                map.InstanceId != expected.Number || expected.Registration != null &&
                map.Binding?.RegisteredId is Guid r && r != expected.Registration)) return Changed();
            bool current = world != null && map != null && list != null && list.ReceivedAt <= cutoff &&
                list.ReceivedAt - issued >= TimeSpan.FromMilliseconds(list.PingMs) &&
                (scope.WorldRegistration == null || scope.WorldRegistration == world.Binding?.RegisteredId) &&
                (expected.Registration == null || expected.Registration == map.Binding?.RegisteredId) &&
                WorldRegistration.IsCurrent(world, list, now, map.ConnectedAtUtc);
            var entry = current ? list!.RegisteredMaps!.FirstOrDefault(m => m.InstanceId == expected.Number) : null;
            bool registered = entry != null && (scope.WorldLink != world!.LinkGeneration ||
                expected.PreviousGeneration == null || entry.RegistrationGeneration != expected.PreviousGeneration);
            unknown |= !current;
            missing |= current && !registered;
            checks.Add(new(VerificationKind.Registration, !current ? VerificationState.Waiting :
                registered ? VerificationState.Confirmed : VerificationState.Missing, expected.Id,
                expected.Name, current ? list!.ReceivedAt : null));
        }
        if (!missing && !unknown) return Result(ServiceReadiness.Ready);
        return expired && missing ? Result(ServiceReadiness.Degraded) : Wait();
    }
}
