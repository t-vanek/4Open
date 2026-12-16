using FourOpen.Agent.Contracts;

namespace FourOpen.Orchestrator.Host;

// Process, CT response and a World's registration list are independent observations.
internal static class InstanceMonitoring
{
    internal static Snapshot Project(AgentOptions node, AgentSessions sessions, Snapshot source)
        => Project(node, sessions.ReadServices(), source);

    internal static Snapshot Project(AgentOptions node, Dictionary<uint, AgentObservation> observations, Snapshot source)
    {
        var definitions = InstanceRegistry.Definitions(node);
        var routes = source.Services.Where(s => s.AgentObserved).ToDictionary(s => s.Id);
        var rawSamples = source.Latest.Services.ToDictionary(s => s.ServiceId);
        var samples = new List<ServiceSample>();
        var services = new List<Service>();
        foreach (var item in definitions)
        {
            var id = item.Kind == InstanceServiceKind.Patch ? (uint)node.ServiceId : item.Address;
            var route = item.Route(node);
            var remote = route == null ? null : routes.GetValueOrDefault(route.Value);
            var observed = observations.GetValueOrDefault(item.Address);
            var binding = node.EnableControl && observed is { RegisteredId: Guid registered, ControllableIdentity: Guid identity }
                ? ServiceBinding.Remote(node.NodeId, registered, identity) : ServiceBinding.Observer(node.NodeId);
            uint status = binding.Driver == ServiceDriver.Agent
                ? observed!.Process switch { AgentProcess.Running => 4u, AgentProcess.Stopped => 1u, _ => 0u } : 0u;
            services.Add(new(id, item.Group, (byte)item.Kind, item.ServerId, 0,
                item.Name ?? $"{item.Kind} {item.ServerId}", status,
                remote?.LinkState ?? (route == null ? "NotConfigured" : "Disconnected"))
            {
                AgentObserved = true, HostLabel = node.NodeName, ControlMode = status == 0 ? "MonitorOnly" : "Agent",
                Binding = binding, LinkGeneration = remote?.LinkGeneration ?? (status == 0 ? null : 0L),
                ConnectedAtUtc = remote?.ConnectedAtUtc, Activity = item.Kind switch
                {
                    InstanceServiceKind.Login or InstanceServiceKind.Patch => ServiceActivity.Connections,
                    InstanceServiceKind.TLog => ServiceActivity.LogEvents, _ => ServiceActivity.Players
                }
            });
            if (remote != null && rawSamples.TryGetValue(remote.Id, out var sample))
                samples.Add(sample with { ServiceId = id });
        }
        var latest = new Telemetry(source.Latest.ServerEpoch, source.Latest.SampleSequence, samples.ToArray(), [])
        {
            Agent = observations[AgentProtocol.Patch], AgentServices = observations.Values.ToArray(),
            Host = source.Latest.Host, CapturedAtUtc = source.Latest.CapturedAtUtc,
            LastMonitorCycleUtc = source.Latest.LastMonitorCycleUtc
        };
        return new(new(source.Cursor.ServerEpoch, 0), source.AutoStart,
            definitions.Select(s => s.Group).Distinct().Order().Select(g =>
                new NamedItem(g, g == 0 ? "Globální služby" : $"Skupina {g}")).ToArray(),
            [new(0, node.NodeName)], definitions.Select(s => s.Kind).Distinct().Order()
                .Select(k => new NamedItem((byte)k, k.ToString())).ToArray(), services.ToArray(), latest);
    }

    internal static Snapshot Filter(Snapshot state, byte[]? groups)
    {
        if (groups == null) return state;
        var services = state.Services.Where(s => groups.Contains(s.GroupId)).ToArray();
        var ids = services.Select(s => s.Id).ToHashSet();
        return state with
        {
            Services = services,
            Groups = state.Groups.Where(g => groups.Contains(g.Id)).ToArray(),
            ServiceTypes = state.ServiceTypes.Where(t => services.Any(s => s.TypeId == t.Id)).ToArray(),
            Latest = state.Latest with
            {
                Services = state.Latest.Services.Where(s => ids.Contains(s.ServiceId)).ToArray(),
                AgentServices = state.Latest.AgentServices?.Where(s => ids.Contains(s.ServiceId)).ToArray()
            }
        };
    }

    internal static InstanceInventory Measure(InstanceInventory inventory, Snapshot view, DateTimeOffset now)
    {
        var services = view.Services.ToDictionary(s => s.Id);
        var samples = view.Latest.Services.ToDictionary(s => s.ServiceId);
        var reports = view.Latest.AgentServices!.ToDictionary(s => s.ServiceId);
        var byId = inventory.Services.ToDictionary(s => s.Id);
        uint Key(InstanceService s) => s.Kind == InstanceServiceKind.Patch
            ? view.Latest.Agent!.ServiceId : AgentProtocol.Address(s.Group, (byte)s.Kind, s.ServerId);

        InstanceService Evaluate(InstanceService item)
        {
            var key = Key(item);
            var service = services[key];
            var report = reports.GetValueOrDefault(key);
            if (report?.RegisteredId is Guid expected && item.Id != expected) report = null;
            var channel = Channel(service, samples.GetValueOrDefault(key), now);
            var registration = MapLinkState.Unknown;
            uint? players = null;
            if (item.WorldId is Guid parent && byId.TryGetValue(parent, out var world))
            {
                var worldKey = Key(world);
                var sample = samples.GetValueOrDefault(worldKey);
                if (WorldRegistration.IsCurrent(services[worldKey], sample, now, service.ConnectedAtUtc))
                {
                    var match = sample!.RegisteredMaps!.FirstOrDefault(m => m.InstanceId == item.ServerId);
                    registration = match == null ? MapLinkState.Missing : MapLinkState.Registered;
                    players = match?.RegisteredPlayers;
                }
            }
            return item with { MonitoringSupported = report?.SupportsReading == true,
                Measurement = new(report, channel, registration, players) };
        }
        return inventory with { Services = inventory.Services.Select(Evaluate).ToArray() };
    }

    private static ControlChannelState Channel(Service service, ServiceSample? sample, DateTimeOffset now)
    {
        if (service.LinkState == "NotConfigured") return ControlChannelState.NotConfigured;
        if (service.LinkState != "Connected") return ControlChannelState.Disconnected;
        if (sample == null || service.LinkGeneration is not > 0 || sample.LinkGeneration != service.LinkGeneration ||
            sample.ReceivedAt < service.ConnectedAtUtc || sample.ReceivedAt > now)
            return now - service.ConnectedAtUtc > TimeSpan.FromSeconds(60) ? ControlChannelState.Stale : ControlChannelState.Waiting;
        return now - sample.ReceivedAt > TimeSpan.FromSeconds(60) ? ControlChannelState.Stale : ControlChannelState.Current;
    }
}
