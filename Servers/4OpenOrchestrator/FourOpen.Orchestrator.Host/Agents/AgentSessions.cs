using System.Net;
using FourOpen.Agent.Contracts;
using FourOpen.Orchestrator.Core;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace FourOpen.Orchestrator.Host;

public sealed record AgentNodeOptions(Guid NodeId, string NodeName, byte PatchServerId)
{
    public InstanceServiceOptions[]? Services { get; init; }
    public bool EnableControl { get; init; }
    public bool EnableAutomation { get; init; }
}

public sealed class AgentOptions
{
    public bool Enabled { get; set; }
    internal bool EnableControl { get; init; }
    internal bool EnableAutomation { get; init; }
    public InstanceServiceOptions[]? Services { get; set; }
    public string EnvironmentId { get; set; } = "";
    public string NodeName { get; set; } = "";
    public Guid NodeId { get; set; }
    public AgentNodeOptions[] Nodes { get; set; } = [];
    internal byte PatchServerId { get; init; } = 1;
    internal int ServiceId => 5 << 8 | PatchServerId;
    public string Address { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 7444;
    public string ServerPfx { get; set; } = "";
    public string? ServerPassword { get; set; }
    public string ClientCa { get; set; } = "";

    internal void Validate()
    {
        static bool Label(string? s) => s is { Length: > 0 and <= 64 } && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
        if (Nodes.Any(n => n.EnableAutomation && !n.EnableControl))
            throw new InvalidOperationException("EnableAutomation requires EnableControl for that instance.");
        if (Nodes.Length > 0 && (NodeId != Guid.Empty || NodeName != "" || Services != null ||
            Nodes.Any(n => n.NodeId == Guid.Empty || n.PatchServerId == 0 || !Label(n.NodeName)) ||
            Nodes.Select(n => n.NodeId).Distinct().Count() != Nodes.Length ||
            Nodes.Select(n => n.NodeName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != Nodes.Length ||
            Nodes.Select(n => n.PatchServerId).Distinct().Count() != Nodes.Length))
            throw new InvalidOperationException("Set unique agent nodes, names and Patch server IDs.");
        if (Nodes.Length == 0 && (NodeId == Guid.Empty || !Label(NodeName)) || !Label(EnvironmentId) ||
            !IPAddress.TryParse(Address, out var address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) ||
            Port is < 1 or > 65535 || !Path.IsPathFullyQualified(ServerPfx) || !Path.IsPathFullyQualified(ClientCa))
            throw new InvalidOperationException("Set Agents node, environment, explicit listener address and absolute TLS paths.");
        foreach (var node in Instances()) InstanceRegistry.Validate(node);
    }

    internal IEnumerable<AgentOptions> Instances() => Nodes.Length == 0 ? [this] : Nodes.Select(For);

    internal void BindPatch(ControlServerOptions options)
    {
        var routes = new HashSet<uint>();
        var endpoints = new HashSet<(string, int)>();
        foreach (var node in Instances())
        foreach (var item in InstanceRegistry.Definitions(node))
        {
            if (item.Route(node) is not uint route) continue;
            var matches = options.Servers.Where(s => AgentProtocol.Address(s.Group, s.Type, s.ServerId) == route).ToArray();
            if (!options.ConfiguredServersOnly || matches.Length != 1 || !routes.Add(route) ||
                matches[0] is not { Process: null, MonitorChannel: true, PeerTls: not null } remote ||
                string.IsNullOrWhiteSpace(remote.Host) || remote.Host != remote.Host.Trim() ||
                remote.Host.TrimEnd('.').ToLowerInvariant() is "patchsvr" or "localhost" or "loginsvr" or "logsvr" or "worldsvr" or "mapsvr" ||
                (IPAddress.TryParse(remote.Host, out var address) && IPAddress.IsLoopback(address)) ||
                !endpoints.Add((remote.Host.TrimEnd('.').ToLowerInvariant(), remote.Port)))
                throw new InvalidOperationException($"Require a unique remote CT endpoint with TLS for {node.NodeName} {item.Kind}.");
            options.ObservedServices.Add(route);
            if (route == AgentProtocol.Patch) options.ObservationOnlyServiceId = route;
        }
    }

    internal AgentOptions For(AgentNodeOptions node) => new()
    {
        EnableControl = node.EnableControl, EnableAutomation = node.EnableAutomation,
        EnvironmentId = EnvironmentId, NodeId = node.NodeId, NodeName = node.NodeName, PatchServerId = node.PatchServerId, Services = node.Services
    };
}

// The agent authenticates a registered installation and never supplies its inventory.
public sealed class AgentSessions(AgentOptions options, TimeProvider clock)
{
    private readonly Lock _gate = new();
    private AgentBinding? _binding;
    private AgentRegistration? _registration;
    private ServiceAssignment[] _assignments = [];
    private Live? _live;
    private bool _registryAvailable;
    private DateTimeOffset? _lastReport;
    public string NodeName => options.NodeName;
    internal Guid NodeId => options.NodeId;

    private sealed class Live(string connection, Guid id, DateTimeOffset until, Action abort, long now)
    {
        public readonly string Connection = connection;
        public readonly Guid Id = id;
        public readonly DateTimeOffset Until = until;
        public readonly Action Abort = abort;
        public AgentRegistration? Registration { get; init; }
        public Guid? JournalId { get; init; }
        public string? Version { get; init; }
        public bool Control { get; init; }
        public InfrastructureReading? Infrastructure;
        public JournalHealth Journal;
        public long Received = now;
        public long Sequence;
        public Dictionary<uint, Guid>? Expected { get; init; }
        public Dictionary<uint, ServiceReading> Readings = [];
        public ServiceReading? Reading => Readings.GetValueOrDefault(AgentProtocol.Patch);
    }

    private static string Pin(string value) =>
        value.Length == 64 && value.All(char.IsAsciiHexDigit) ? value.ToUpperInvariant() :
            throw new ArgumentException("Expected SHA-256 leaf certificate fingerprint (64 hex digits).");

    internal async Task Rotate(ControlDb db, string expected, string replacement)
    {
        var oldPin = Pin(expected);
        var newPin = Pin(replacement);
        if (oldPin == newPin) throw new ArgumentException("The replacement certificate must be different.");

        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        await InstanceRegistry.CheckCertificate(db, options, newPin);
        var row = await db.AgentBindings.SingleAsync(b => b.EnvironmentId == options.EnvironmentId &&
            b.ServiceId == options.ServiceId);
        if (row.NodeId != options.NodeId || row.Fingerprint != oldPin)
            throw new InvalidOperationException("The approved node or current certificate does not match.");
        if (await db.AgentOperations.AnyAsync(x => x.ActiveNode == options.NodeId))
            throw new InvalidOperationException("Reconcile pending service actions before rotating the agent.");
        var probes = db.AgentProbes.Where(r => r.EnvironmentId == options.EnvironmentId &&
            r.NodeId == options.NodeId && r.BindingRevision == row.Revision);
        if (await probes.AnyAsync(r => r.Status == ProbeStatus.Queued || r.Status == ProbeStatus.Issued))
            throw new InvalidOperationException("Resolve pending Patch checks before rotation. For emergency revocation use --revoke-agent.");

        // Before the first rotation the journal is pinned by the issued steps. Keep it across
        // subsequent rotations even when no new check has been issued since the previous one.
        var ids = await probes.Where(r => r.JournalId != null).Select(r => r.JournalId)
            .Distinct().OrderBy(id => id).Take(2).ToListAsync();
        if (ids.Count > 1 || ids.Count == 1 && row.PinnedJournalId != null && ids[0] != row.PinnedJournalId)
            throw new InvalidOperationException("Inconsistent Patch journal history. Verify the original volume.");
        row.PinnedJournalId ??= ids.SingleOrDefault();
        row.Fingerprint = newPin;
        row.Revision++;
        db.Audit.Add(new(null, "Agent.Binding", "Rotated", row.NodeId));
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    internal async Task Register(ControlDb db, string? fingerprint)
    {
        if (fingerprint != null) fingerprint = Pin(fingerprint);
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var row = await db.AgentBindings.FindAsync(options.EnvironmentId, options.ServiceId);
        if (row != null && row.NodeId != options.NodeId)
            throw new InvalidOperationException("The Patch route is reserved for its original instance.");
        if (fingerprint != null)
        {
            await InstanceRegistry.CheckCertificate(db, options, fingerprint);
            await InstanceRegistry.EnsureRegistered(db, options);
        }
        if (row == null)
        {
            if (fingerprint == null) throw new InvalidOperationException("No approval for this environment.");
            row = new() { EnvironmentId = options.EnvironmentId, ServiceId = options.ServiceId, NodeId = options.NodeId };
            db.AgentBindings.Add(row);
        }
        if (row.Fingerprint == fingerprint)
        {
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return;
        }
        if (row.Fingerprint != null && fingerprint != null)
            throw new InvalidOperationException("Use --rotate-agent to replace an approved certificate.");
        row.Fingerprint = fingerprint;
        row.PinnedJournalId = null;
        row.Revision++;
        db.Audit.Add(new(null, "Agent.Binding", fingerprint == null ? "Revoked" : "Approved", options.NodeId));
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    internal void Update(AgentBinding? binding, bool available, AgentRegistration? registration = null,
        ServiceAssignment[]? assignments = null)
    {
        lock (_gate)
        {
            if (!available || binding?.NodeId != options.NodeId || binding.EnvironmentId != options.EnvironmentId ||
                binding.ServiceId != options.ServiceId) binding = null;
            if (registration != null && (registration.InstanceId != options.NodeId ||
                registration.EnvironmentId != options.EnvironmentId || registration.Revision <= 0 ||
                registration.PatchId == Guid.Empty)) binding = null;
            if (binding?.Revision != _binding?.Revision || binding?.Fingerprint != _binding?.Fingerprint ||
                registration != _registration || !_assignments.SequenceEqual(assignments ?? []))
            {
                Drop();
                _lastReport = null;
            }
            _binding = binding;
            _registration = registration;
            _assignments = assignments ?? [];
            _registryAvailable = available;
            Expire();
        }
    }

    private void Drop()
    {
        var previous = _live;
        _live = null;
        previous?.Abort();
    }

    private double Age(Live current) => clock.GetElapsedTime(current.Received).TotalMilliseconds;

    private void Expire()
    {
        if (_live is { } current && (Age(current) >= AgentProtocol.ExpiresMs || clock.GetUtcNow() >= current.Until))
            Drop();
    }

    internal bool Approved(string fingerprint)
    {
        lock (_gate) return _binding?.Fingerprint != null && _binding.Fingerprint == fingerprint;
    }

    internal AgentSession Open(AgentHello hello, Guid epoch, string connection, string fingerprint, DateTimeOffset until, Action abort)
    {
        lock (_gate)
        {
            Expire();
            if (_live != null || _binding?.Fingerprint == null || fingerprint != _binding.Fingerprint ||
                until <= clock.GetUtcNow() || hello is not { ProtocolVersion: AgentProtocol.Version, AgentVersion.Length: > 0 and <= 40 }
                || hello.NodeId != options.NodeId || hello.EnvironmentId != options.EnvironmentId || hello.BootId == Guid.Empty)
                throw new HubException("AgentDenied");
            var assigned = hello.SupportsInventory && hello.SupportsRegistration && _registration != null &&
                _assignments.Length > 0 ? _assignments : null;
            _live = new(connection, Guid.NewGuid(), until, abort, clock.GetTimestamp()) {
                Expected = assigned?.ToDictionary(a => a.Address, a => a.Id),
                Registration = hello.SupportsRegistration ? _registration : null,
                JournalId = hello.JournalId,
                Control = options.EnableControl && hello.SupportsProcessControl && assigned != null && hello.JournalId.GetValueOrDefault() != Guid.Empty,
                Version = System.Version.TryParse(hello.AgentVersion, out var version) ? version.ToString() : null
            };
            return new(epoch, _live.Id, _binding.Revision, AgentProtocol.ReportMs, AgentProtocol.ExpiresMs)
                { Registration = _live.Registration, Assignments = assigned?.ToArray(), AcceptInfrastructure = true, AllowProcessControl = _live.Control };
        }
    }

    internal void Report(string connection, AgentFrame frame)
    {
        lock (_gate)
        {
            Expire();
            if (_live is not { } current || current.Connection != connection || frame == null || frame.SessionId != current.Id ||
                frame.BindingRevision != _binding?.Revision || frame.Sequence <= current.Sequence ||
                frame.Registration != current.Registration ||
                frame.Services == null || frame.Services.Length != (current.Expected?.Count ?? 1) ||
                frame.Infrastructure is { } system && !ValidInfrastructure(system) ||
                !Enum.IsDefined(frame.Journal) ||
                frame.Journal == JournalHealth.Readable && current.JournalId.GetValueOrDefault() == Guid.Empty)
                throw new HubException("InvalidObservation");
            // Validate the entire frame before advancing the sequence or refreshing the lease.
            var readings = new Dictionary<uint, ServiceReading>();
            foreach (var sample in frame.Services)
            {
                if (sample == null || !readings.TryAdd(sample.ServiceId, sample) ||
                    sample.SampleAgeMs is < 0 or >= AgentProtocol.FreshMs ||
                    (current.Expected == null ? sample.ServiceId != AgentProtocol.Patch || sample.RegisteredId != null :
                        !current.Expected.TryGetValue(sample.ServiceId, out var id) || sample.RegisteredId != id) ||
                    !Enum.IsDefined(sample.State) || (sample.State == ObservedState.Unknown ? sample.InstanceIdentity != null :
                        sample.InstanceIdentity == null || sample.InstanceIdentity == Guid.Empty))
                    throw new HubException("InvalidObservation");
            }
            current.Received = clock.GetTimestamp();
            current.Sequence = frame.Sequence;
            current.Readings = readings;
            current.Infrastructure = frame.Infrastructure;
            current.Journal = frame.Journal;
            _lastReport = clock.GetUtcNow();
        }
    }

    private static bool ValidInfrastructure(InfrastructureReading reading)
    {
        static bool Capacity(long? total, long? available) => total == null && available == null ||
            total > 0 && available >= 0 && available <= total;
        return reading.AgeMs is >= 0 and < AgentProtocol.FreshMs &&
            reading.Platform is "Linux" or "Windows" or "Other" &&
            reading.SystemVersion is { Length: > 0 and <= 48 } && Version.TryParse(reading.SystemVersion, out _) &&
            Enum.TryParse<System.Runtime.InteropServices.Architecture>(reading.Architecture, out var arch) &&
            Enum.IsDefined(arch) && arch.ToString() == reading.Architecture &&
            reading.AvailableProcessors is > 0 and <= 65536 && reading.UptimeSeconds is >= 0 and <= 3155760000 &&
            reading.CpuPercent is null or (>= 0 and <= 100) &&
            Capacity(reading.TotalMemoryBytes, reading.AvailableMemoryBytes) &&
            Capacity(reading.VolumeBytes, reading.FreeVolumeBytes) &&
            (reading.ReceiveBytesPerSecond == null && reading.SendBytesPerSecond == null ||
             reading.ReceiveBytesPerSecond >= 0 && reading.SendBytesPerSecond >= 0);
    }

    internal sealed record ProbeTarget(string Connection, Guid SessionId, long Revision, Guid JournalId);

    internal ProbeTarget? CurrentProbeTarget()
    {
        lock (_gate)
        {
            Expire();
            if (_binding?.Fingerprint == null || _live is not { JournalId: Guid journal, Reading: { } sample } current ||
                current.Journal is JournalHealth.Disabled or JournalHealth.Unavailable ||
                journal == Guid.Empty || Age(current) + sample.SampleAgeMs >= AgentProtocol.FreshMs) return null;
            return new(current.Connection, current.Id, _binding.Revision, journal);
        }
    }

    internal sealed record ControlTarget(ProbeTarget Channel, long InventoryRevision, ServiceReading Reading);

    internal ControlTarget? CurrentControlTarget(uint address, bool resultOnly = false)
    {
        lock (_gate)
        {
            if (CurrentProbeTarget() is not { } target ||
                _live is not { Control: true, Registration: { } registration, Journal: JournalHealth.Readable } live ||
                !live.Readings.TryGetValue(address, out var reading) || reading.RegisteredId == null ||
                _binding!.PinnedJournalId is Guid pinned && pinned != target.JournalId ||
                !resultOnly && (reading.InstanceIdentity == null || Age(live) + reading.SampleAgeMs >= AgentProtocol.FreshMs))
                return null;
            return new(target, registration.Revision, reading);
        }
    }

    internal sealed record Diagnostics(AgentObservation Node, string? Version, long Revision,
        Guid? JournalId, AgentJournalStatus Journal);

    internal Diagnostics Describe()
    {
        lock (_gate)
        {
            var node = Read();
            var journal = node.Link != AgentLink.Live ? AgentJournalStatus.Unverified : _live?.Journal switch
            {
                JournalHealth.Readable => AgentJournalStatus.Readable,
                JournalHealth.Unavailable => AgentJournalStatus.Unavailable,
                JournalHealth.Disabled => AgentJournalStatus.Disabled,
                _ when _live?.JournalId.GetValueOrDefault() is Guid id && id != Guid.Empty => AgentJournalStatus.Advertised,
                _ => AgentJournalStatus.Disabled
            };
            return new(node, _live?.Version, _binding?.Revision ?? 0, _live?.JournalId, journal);
        }
    }

    internal void Close(string connection)
    {
        lock (_gate) if (_live?.Connection == connection) _live = null;
    }

    internal AgentObservation Read()
    {
        lock (_gate)
        {
            Expire();
            return Observation(AgentProtocol.Patch, (uint)options.ServiceId);
        }
    }

    internal AgentObservation[] RoutedObservations()
    {
        var states = ReadServices();
        return InstanceRegistry.Definitions(options)
            .Where(s => s.Route(options) != null && states.ContainsKey(s.Address))
            .Select(s => states[s.Address] with { ServiceId = s.Route(options)!.Value }).ToArray();
    }

    internal Dictionary<uint, AgentObservation> ReadServices()
    {
        lock (_gate)
        {
            Expire();
            return ServiceObservations();
        }
    }

    private Dictionary<uint, AgentObservation> ServiceObservations()
    {
        var states = _assignments.ToDictionary(a => a.Address, a => Observation(a.Address,
            a.Address == AgentProtocol.Patch ? (uint)options.ServiceId : a.Address));
        states.TryAdd(AgentProtocol.Patch, Observation(AgentProtocol.Patch, (uint)options.ServiceId));
        return states;
    }

    // One lock for identity, process readings and machine statistics. No Agent wall clock is trusted.
    internal sealed record InstanceFrame(DateTimeOffset CapturedAtUtc, string? Version,
        Dictionary<uint, AgentObservation> Services, InfrastructureSample? Infrastructure);

    internal InstanceFrame CaptureInstance()
    {
        lock (_gate)
        {
            Expire();
            var observations = ServiceObservations();
            var node = observations[AgentProtocol.Patch];
            var now = clock.GetUtcNow();
            InfrastructureSample? sample = null;
            if (node.Link == AgentLink.Live && _live is { Infrastructure: { } reading } current &&
                Age(current) + reading.AgeMs < AgentProtocol.FreshMs && node.LastReportUtc is { } received &&
                received <= now && now - received < TimeSpan.FromMilliseconds(AgentProtocol.FreshMs - reading.AgeMs))
            {
                var measured = received.AddMilliseconds(-reading.AgeMs);
                sample = new(measured, measured.AddMilliseconds(AgentProtocol.FreshMs), reading.Platform,
                    reading.SystemVersion, reading.Architecture, reading.InContainer, reading.AvailableProcessors,
                    reading.UptimeSeconds, reading.CpuPercent, reading.TotalMemoryBytes, reading.AvailableMemoryBytes,
                    reading.VolumeBytes, reading.FreeVolumeBytes, reading.ReceiveBytesPerSecond, reading.SendBytesPerSecond);
            }
            return new(now, _live?.Version, observations, sample);
        }
    }

    private AgentObservation Observation(uint address, uint displayedId)
    {
        var sample = _live?.Readings.GetValueOrDefault(address);
        var link = !_registryAvailable ? AgentLink.Unverified : _binding?.Fingerprint == null ? AgentLink.Revoked :
            _live == null ? AgentLink.Offline : _live.Reading == null ? AgentLink.Synchronizing :
            Age(_live) + (sample?.SampleAgeMs ?? 0) >= AgentProtocol.FreshMs ? AgentLink.Delayed : AgentLink.Live;
        var state = link == AgentLink.Live ? sample?.State : null;
        return new(displayedId, options.NodeId, options.NodeName, link, state switch
        {
            ObservedState.Running => AgentProcess.Running,
            ObservedState.Stopped => AgentProcess.Stopped,
            _ => AgentProcess.Unknown
        }, _lastReport)
        {
            SupportsReading = address == AgentProtocol.Patch || _live?.Expected?.ContainsKey(address) == true,
            SampleAgeMs = sample?.SampleAgeMs ?? 0,
            ControllableIdentity = CurrentControlTarget(address)?.Reading.InstanceIdentity,
            RegisteredId = sample?.RegisteredId
        };
    }
}
