using System;

namespace FourOpen.Orchestrator.Contracts.V2;

// Stable service identity belongs to the installation, independently of process lifetimes.
public enum InstanceServiceKind : byte { Login = 2, World = 3, Map = 4, Patch = 5, TLog = 7 }
public sealed record InstanceService(Guid Id, InstanceServiceKind Kind, byte Group, byte ServerId,
    string Name, Guid? WorldId, bool MonitoringSupported)
{
    public InstanceMeasurement? Measurement { get; init; }
}
public enum ControlChannelState { NotConfigured, Disconnected, Waiting, Current, Stale }
public enum MapLinkState { Unknown, Registered, Missing }
public sealed record InstanceMeasurement(AgentObservation? Observation, ControlChannelState Channel,
    MapLinkState Registration, uint? RegisteredPlayers);
public sealed record InstanceInventory(Guid InstanceId, string EnvironmentId, string Name, long Revision,
    InstanceService[] Services);

// No certificate, journal ID or process handle leaves the host.
public enum AgentJournalStatus { Unverified, Disabled, Advertised, Readable, Unavailable, Changed }
public sealed record AgentDiagnosticsQuery(Guid RequestId, Guid? OperationId = null);
public sealed record AgentProbeRequest(Guid RequestId, Guid OperationId, Guid NodeId, long BindingRevision);
public sealed record AgentProbeItem(Guid OperationId, Guid StepId, string Status, string? Observation,
    DateTimeOffset StartByUtc, DateTimeOffset? FinishedUtc);
public sealed record AgentDiagnosticsPage(AgentObservation Node, string? Version, AgentJournalStatus Journal,
    long BindingRevision, bool Pending, AgentProbeItem[] History, AgentProbeItem? Match)
{
    // Absent on hosts before 0.5.1.
    public InstanceInventory? Instance { get; init; }
}
