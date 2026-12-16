using Microsoft.AspNetCore.SignalR;

namespace FourOpen.Orchestrator.Host;

// One listener per environment. Each node has a distinct certificate binding, queue and projection.
public sealed class AgentFleet
{
    internal AgentRuntime[] Nodes { get; }

    public AgentFleet(AgentOptions options, TimeProvider clock)
    {
        Nodes = options.Nodes.Select(n =>
        {
            var config = options.For(n);
            var sessions = new AgentSessions(config, clock);
            return new AgentRuntime(config, sessions, new AgentProbes(config, sessions, clock));
        }).ToArray();
    }

    internal AgentRuntime? Find(AgentTarget? target) =>
        Nodes.FirstOrDefault(n => n.Choice.Target == target);

    internal AgentRuntime Require(Guid? id) =>
        Nodes.SingleOrDefault(n => n.Options.NodeId == id)
        ?? throw new InvalidOperationException("Specify a configured node with --agent-node NODE_ID.");
}

internal sealed class AgentRuntime(AgentOptions options, AgentSessions sessions, AgentProbes probes)
{
    internal AgentOptions Options { get; } = options;
    internal AgentSessions Sessions { get; } = sessions;
    internal AgentProbes Probes { get; } = probes;
    internal AgentChoice Choice { get; } = new(new(options.EnvironmentId, options.NodeId, (uint)options.ServiceId), options.NodeName);
    internal StoppedObservations Stopped { get; } = new();
    internal volatile IReadOnlyDictionary<Guid, AgentAutomation>? Automation;
    private volatile Snapshot? _current;
    internal Snapshot? Current => _current;
    private readonly Dictionary<string, (SnapshotDelivery Delivery, byte[]? Groups)> _streams = [];

    internal SnapshotBatch Project(Snapshot source, long interruptions)
    {
        var sample = InstanceMonitoring.Project(Options, Sessions, source);
        if (Options.EnableAutomation && Automation is { } settings)
        {
            foreach (var (index, service) in sample.Services.Index())
                if (service.Binding is { Driver: ServiceDriver.Agent, RegisteredId: Guid id } binding)
                    sample.Services[index] = service with
                    {
                        Binding = binding with { Actions = binding.Actions | ServiceActions.Recovery | ServiceActions.Maintenance },
                        Automation = settings.GetValueOrDefault(id) ?? new(Guid.Empty, false, false)
                    };
        }
        var batch = SnapshotBatch.Compare(_current, sample, interruptions);
        _current = batch.State;
        return batch;
    }

    internal async Task<bool> Publish(SnapshotBatch source, Func<string, IClientProxy> client, bool valid,
        string[] recipients, bool pending, CancellationToken token, Sessions operators, AccessPolicy policy)
    {
        var batch = Project(source.State, source.Interruptions);
        foreach (var old in _streams.Keys.Except(recipients).ToArray()) _streams.Remove(old);
        var sends = new List<Task<bool>>();
        foreach (var connection in recipients)
        {
            if (operators.Authorize(connection) is not { } op || operators.Target(connection) != Choice.Target) continue;
            var groups = policy.ServiceGroups(op);
            var known = _streams.TryGetValue(connection, out var previous);
            var delivery = previous.Delivery ?? new SnapshotDelivery(client);
            // A filtered-out delta would leave a hole in the cursor. Resynchronize without sending it.
            bool scopeChanged = known && ((groups == null) != (previous.Groups == null) ||
                groups != null && !groups.SequenceEqual(previous.Groups!));
            if (scopeChanged || groups != null && (!known || batch.Changes.Any(c => !groups.Contains(c.Service.GroupId))))
                delivery.Interrupted();
            _streams[connection] = (delivery, groups);
            var restricted = groups == null ? batch : batch with
            {
                State = InstanceMonitoring.Filter(batch.State, groups),
                Changes = batch.Changes.Where(c => groups.Contains(c.Service.GroupId)).ToArray()
            };
            sends.Add(delivery.Send(restricted, valid, [connection], [], pending, token));
        }
        return (await Task.WhenAll(sends)).All(ok => ok);
    }

    internal void Interrupted()
    {
        foreach (var stream in _streams.Values) stream.Delivery.Interrupted();
    }
}
