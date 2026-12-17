namespace FourOpen.Communication.GameHost;

[Flags]
public enum Capability { None = 0, Simulation = 1, Population = 2, Restart = 4 }
public sealed record NodeGrant(string NodeId, string AgentId);
public sealed record ServiceGrant(string ServiceId, string NodeId, PeerRole Role, string Digest, Capability Allowed);
public sealed record AgentSession(string NodeId, PeerIdentity Agent, Guid BootId, Guid SessionId);

// ProcessId is a fresh UUID on each service start, never a reusable OS process number.
public sealed record ServiceHello(PeerIdentity Identity, Guid ProcessId, long Generation, Capability Offered);
public sealed record ServiceObservation(string ServiceId, string ContainerId, string Digest, long Generation,
    Guid ProcessId, bool Managed, bool Running, ServiceHello? Hello);
public sealed record DirectoryReport(Guid BootId, Guid SessionId, ServiceObservation[] Observations, string[] Removed);
public sealed record ServiceRoute(AgentSession Link, long AssignmentRevision, PeerIdentity Service,
    string ContainerId, string Digest, long Generation, Guid ProcessId, Capability Capabilities);
public enum DirectoryUpdate { Accepted, Stale, SnapshotRequired, Conflict, Expired }

/// <summary>One approved world and assignment revision. The control process receives reports
/// exclusively from the authenticated agent. The agent binds each hello to a local service
/// connection and its actual container before including it in its inventory.</summary>
public sealed class GameDirectory
{
    private sealed class Node(AgentSession session, long now)
    {
        public AgentSession Session { get; } = session;
        public long Last = now;
        public long Sequence;
        public long Required;
        public bool Ready;
        public Dictionary<string, ServiceObservation> Entries = new(StringComparer.Ordinal);
        public readonly Dictionary<string, (long Received, TimeSpan Lifetime)> ObservedAt = new(StringComparer.Ordinal);
    }

    public const int MaxServices = 64;
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(10);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Node> _connected = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _agents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ServiceGrant> _approved = new(StringComparer.Ordinal);
    // At most one incarnation per approved service. Survives a missing service, an empty
    // inventory and agent reconnects over the lifetime of this assignment.
    private readonly Dictionary<string, (long Generation, Guid Process, string Container)> _incarnations = [];
    private readonly TimeProvider _clock;
    public PeerIdentity Controller { get; }
    public long AssignmentRevision { get; }
    public ServiceGrant[] Assignments => _approved.Values.OrderBy(x => x.ServiceId, StringComparer.Ordinal).ToArray();

    public GameDirectory(PeerIdentity controller, long assignmentRevision, IEnumerable<NodeGrant> nodes,
        IEnumerable<ServiceGrant> grants, TimeProvider? clock = null)
    {
        if (!GameWire.Valid(controller) || controller.Role != PeerRole.Orchestrator || assignmentRevision <= 0)
            throw new InvalidDataException("A verified world controller and a positive revision are required.");
        _clock = clock ?? TimeProvider.System;
        Controller = controller;
        AssignmentRevision = assignmentRevision;
        foreach (var node in nodes)
            if (node == null || !Names.Valid(node.NodeId) || !Names.Valid(node.AgentId) ||
                _agents.ContainsValue(node.AgentId) || !_agents.TryAdd(node.NodeId, node.AgentId))
                throw new InvalidDataException("Duplicate or invalid agent binding.");
        foreach (var grant in grants)
            if (grant == null || !Names.Valid(grant.ServiceId) || !Names.Valid(grant.NodeId) ||
                !_agents.ContainsKey(grant.NodeId) || !Digest(grant.Digest) ||
                !ValidCapabilities(grant.Role, grant.Allowed) || !_approved.TryAdd(grant.ServiceId, grant))
                throw new InvalidDataException("Duplicate or invalid service assignment.");
        if (_approved.Values.GroupBy(x => x.NodeId).Any(g => g.Count() > MaxServices))
            throw new InvalidDataException("Too many services for an agent.");
    }

    public static bool Digest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitUpper);
    public static bool ValidCapabilities(PeerRole role, Capability caps) => role switch
    {
        PeerRole.GameHost => caps is Capability.Simulation or (Capability.Simulation | Capability.Restart),
        PeerRole.Population => caps == Capability.Population,
        _ => false
    };

    // Called after verifying the peer of a new connection. Only this method creates sessions.
    public AgentSession Open(PeerIdentity authenticatedAgent, string nodeId, Guid bootId)
    {
        if (!GameWire.Valid(authenticatedAgent) || authenticatedAgent.Role != PeerRole.Agent ||
            authenticatedAgent.Scope != Controller.Scope || bootId == Guid.Empty || !Names.Valid(nodeId) ||
            _agents.GetValueOrDefault(nodeId) != authenticatedAgent.Id)
            throw new InvalidDataException("Agent is outside the approved topology.");
        var session = new AgentSession(nodeId, authenticatedAgent, bootId, Guid.NewGuid());
        lock (_gate) _connected[nodeId] = new Node(session, _clock.GetTimestamp());
        return session;
    }

    public void Close(AgentSession link)
    {
        lock (_gate)
            if (_connected.GetValueOrDefault(link.NodeId)?.Session == link) _connected.Remove(link.NodeId);
    }

    private bool Fresh(Node node, long now) => _clock.GetElapsedTime(node.Last, now) < Lease;

    public DirectoryUpdate Apply(AgentSession authenticatedLink, GameEnvelope frame)
    {
        GameWire.Validate(frame, authenticatedLink.Agent, Controller, _clock.GetUtcNow());
        if (frame.Kind is not ("directory.snapshot" or "directory.delta") || frame.AssignmentRevision != AssignmentRevision)
            throw new InvalidDataException("Unexpected inventory message or assignment.");
        var report = GameWire.ReadPayload<DirectoryReport>(frame);
        long sequence = frame.Sequence!.Value;
        bool full = frame.Kind == "directory.snapshot";
        lock (_gate)
        {
            if (!_connected.TryGetValue(authenticatedLink.NodeId, out var node) || node.Session != authenticatedLink ||
                report.BootId != node.Session.BootId || report.SessionId != node.Session.SessionId)
                return DirectoryUpdate.Stale;
            var now = _clock.GetTimestamp();
            var remaining = frame.Deadline - _clock.GetUtcNow();
            if (!Fresh(node, now) || remaining <= TimeSpan.Zero) return DirectoryUpdate.Expired;
            if (sequence <= node.Sequence || sequence < node.Required) return DirectoryUpdate.Stale;
            if (!full && (!node.Ready || sequence != node.Sequence + 1))
            {
                node.Ready = false;
                node.Required = sequence;
                return DirectoryUpdate.SnapshotRequired;
            }

            // Build in isolation: a malformed update must never publish an accepted prefix.
            Dictionary<string, ServiceObservation> entries = full ? new(StringComparer.Ordinal) : new(node.Entries);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            bool valid = report.Observations.Length <= MaxServices && report.Removed.Length <= MaxServices &&
                (!full || report.Removed.Length == 0);
            foreach (var id in report.Removed)
                valid &= Names.Valid(id) && seen.Add(id) && entries.Remove(id);
            foreach (var s in report.Observations)
            {
                if (s == null || !Names.Valid(s.ServiceId) || !seen.Add(s.ServiceId))
                {
                    valid = false;
                    break;
                }
                entries[s.ServiceId] = s;
            }
            foreach (var s in entries.Values.Where(Track))
                if (_incarnations.TryGetValue(s.ServiceId, out var previous) &&
                    (previous.Generation > s.Generation || previous.Generation != s.Generation &&
                     previous.Process == s.ProcessId || previous.Generation == s.Generation &&
                     (previous.Process != s.ProcessId || previous.Container != s.ContainerId)))
                    valid = false;
            if (!valid || entries.Count > MaxServices ||
                entries.Values.Where(x => x.Managed).GroupBy(x => x.ContainerId).Any(g => g.Count() > 1))
            {
                node.Ready = false;
                node.Required = sequence;
                return DirectoryUpdate.Conflict;
            }
            foreach (var s in entries.Values.Where(Track))
                _incarnations[s.ServiceId] = (s.Generation, s.ProcessId, s.ContainerId);
            if (full) node.ObservedAt.Clear();
            foreach (var id in report.Removed) node.ObservedAt.Remove(id);
            foreach (var s in report.Observations)
                node.ObservedAt[s.ServiceId] = (now, remaining < Lease ? remaining : Lease);
            node.Entries = entries;
            node.Last = now;
            node.Sequence = sequence;
            node.Required = 0;
            node.Ready = true;
            return DirectoryUpdate.Accepted;

            bool Track(ServiceObservation s) => s is { Managed: true, Running: true, Generation: > 0 } &&
                _approved.TryGetValue(s.ServiceId, out var grant) && grant.NodeId == authenticatedLink.NodeId &&
                grant.Digest == s.Digest && s.ProcessId != Guid.Empty && s.ContainerId is { Length: 64 } &&
                s.ContainerId.All(char.IsAsciiHexDigitLower);
        }
    }

    /// <summary>All routes are resolved from one view. Unmanaged instances never become
    /// eligible. A conflicting claim by a second connected node blocks the stable identity.</summary>
    public ServiceRoute[] Discover(Capability capability)
    {
        if (capability is not (Capability.Simulation or Capability.Population or Capability.Restart))
            throw new ArgumentOutOfRangeException(nameof(capability));
        lock (_gate)
        {
            long now = _clock.GetTimestamp();
            var routes = new List<ServiceRoute>();
            foreach (var (id, grant) in _approved)
            {
                if (!grant.Allowed.HasFlag(capability) || !_connected.TryGetValue(grant.NodeId, out var node) ||
                    !node.Ready || !Fresh(node, now) || !node.Entries.TryGetValue(id, out var observed) ||
                    !node.ObservedAt.TryGetValue(id, out var seen) || _clock.GetElapsedTime(seen.Received, now) >= seen.Lifetime ||
                    observed is not { Managed: true, Running: true, Generation: > 0, Hello: { } hello } ||
                    observed.Digest != grant.Digest || observed.ProcessId == Guid.Empty ||
                    observed.ContainerId is not { Length: 64 } || !observed.ContainerId.All(char.IsAsciiHexDigitLower) ||
                    hello.Identity != new PeerIdentity(Controller.Scope, grant.Role, id) ||
                    hello.ProcessId != observed.ProcessId || hello.Generation != observed.Generation ||
                    !ValidCapabilities(grant.Role, hello.Offered) || !hello.Offered.HasFlag(capability) ||
                    _connected.Values.Any(n => n != node && n.Entries.ContainsKey(id)))
                    continue;
                routes.Add(new(node.Session, AssignmentRevision, hello.Identity, observed.ContainerId,
                    observed.Digest, observed.Generation, observed.ProcessId, grant.Allowed & hello.Offered));
            }
            return routes.OrderBy(r => r.Service.Id, StringComparer.Ordinal).ToArray();
        }
    }
}
