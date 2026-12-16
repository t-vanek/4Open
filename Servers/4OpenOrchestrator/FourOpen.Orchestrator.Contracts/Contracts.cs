// Authenticate the hub connection before OpenSession. Derive operator identity
// and effective permissions on the server. Never serialize the entire session to logs.
using System;
using System.Threading.Tasks;

namespace FourOpen.Orchestrator.Contracts.V2;

public interface IAdminHubV2
{
    Task<Reply<AgentDirectory>> ListAgentNodes(Query request);
    Task<Reply<OpenedSession>> OpenSession(OpenSessionRequest request);
    Task<Reply<ItemSearchResult>> FindItems(FindItemsQuery request);
    Task<Reply<AnnouncementPreview>> PreviewAnnouncement(PreviewAnnouncementQuery request);
    Task<Reply<GameOperation>> SendAnnouncement(SendAnnouncementCommand request);
    Task<Reply<GameOperation>> GetGameOperation(OperationQuery request);
    Task<Reply<RealmDirectory>> GetRealm(RealmQuery request);
    Task<Reply<Snapshot>> GetSnapshot(Query request);
    Task<Reply<InstanceOverview>> GetInstanceOverview(Query request);
    Task<Reply<InfrastructureOverview>> GetInfrastructure(Query request);
    Task<Reply<InstanceSnapshot>> GetInstance(Query request);
    Task<Reply<AgentDiagnosticsPage>> GetAgentDiagnostics(AgentDiagnosticsQuery request);
    Task<Reply<AgentProbeItem>> RequestAgentProbe(AgentProbeRequest request);
    Task<Reply<ServiceHistoryPage>> ListMyServiceActions(ServiceHistoryQuery request);
    Task<Reply<AuditSearchPage>> SearchAudit(AuditSearchQuery request);
    Task<Reply<AuditPage>> GetAudit(AuditQuery request);
    Task<Reply<Health>> Probe(Query request);
    Task<Reply<PreVersionPage>> GetPreVersions(PreVersionQuery request);
    Task<Reply<ServiceActionPlan>> PreviewServiceAction(ServiceActionQuery request);
    Task<Reply<Operation>> ExecuteServiceAction(ConfirmServiceAction request);
    Task<Reply<ServiceActionReport>> GetServiceActionReport(OperationQuery request);
    Task<Reply<Operation>> SetAutoStart(SetAutoStartCommand request);
    Task<Reply<Operation>> ControlService(ServiceCommand request);
    Task<Reply<Operation>> GetOperation(OperationQuery request);
    Task<Reply<ClosedSession>> SuspendSession(Query request);
    Task<Reply<ClosedSession>> CloseSession(Query request);
}

// Server to client notifications. A successful send is not a command receipt.
public interface IAdminEventsV2
{
    Task AutoStartChanged(AutoStartChange change);
    Task ServiceChanged(ServiceChange change);
    Task TelemetryReceived(Telemetry sample);
    Task SnapshotRequired(ResetNotice notice);
    Task SessionEnded(EndNotice notice);
}

// RequestId identifies a single exchange. OperationId spans reconnects.
// ResumeProof is optional, secret, bound to this principal and rotated on resume.
public sealed record OpenSessionRequest(Guid RequestId, int MajorVersion,
    Guid? PreviousSessionId, byte[]? ResumeProof)
{
    public AgentTarget? Target { get; init; }
    public bool SupportsAgentAutomation { get; init; }
    public bool SupportsAgentControl { get; init; }
}
public sealed record AgentTarget(string EnvironmentId, Guid NodeId, uint ServiceId);
public sealed record AgentChoice(AgentTarget Target, string Name);
public sealed record AgentDirectory(AgentChoice[] Nodes);
public sealed record OpenedSession(Guid SessionId, long Generation,
    string[] Permissions, byte[] ResumeProof, Snapshot InitialState)
{
    public Guid OperatorId { get; init; }
    public bool SupportsServiceHistory { get; init; }
    public bool SupportsAuditSearch { get; init; }
    public bool SupportsSecurity { get; init; }
    public AgentChoice? SelectedAgent { get; init; }
    public bool SupportsDomainViews { get; init; }
    public bool SupportsInstance { get; init; }
    public bool SupportsRealms { get; init; }
    public bool SupportsAgentDiagnostics { get; init; }
    public bool SupportsServicePlans { get; init; }
    // Null for unrestricted sessions and older hosts. Any list excludes global writes.
    public byte[]? AllowedServiceGroups { get; init; }
}
public sealed record Query(Guid RequestId);
public sealed record AuditQuery(Guid RequestId, int Limit);
public sealed record AuditEvent(DateTime OccurredUtc, Guid? OperatorId, string Action, string Outcome, Guid? RequestId, Guid? OperationId);
public sealed record AuditPage(AuditEvent[] Entries);
public sealed record OperationQuery(Guid RequestId, Guid OperationId);
public sealed record PreVersionQuery(Guid RequestId, string? Continuation);
public sealed record ServiceCommand(Guid RequestId, Guid OperationId, uint ServiceId, string Action);
public sealed record SetAutoStartCommand(Guid RequestId, Guid OperationId,
    long ExpectedSettingsRevision, bool? Enabled);

// Exactly one of Result and Error must be present. Reject empty GUIDs, absent
// command values, invalid sizes and unsupported versions at the boundary.
public interface IReply { Guid RequestId { get; } Failure? Error { get; } }
public sealed record Reply<T>(Guid RequestId, T? Result, Failure? Error) : IReply where T : class;
public sealed record Failure(string Code, int? RetryAfterMs = null);
public sealed record ClosedSession(Guid SessionId);
public sealed record Health(Guid ServerEpoch, DateTimeOffset ServerTimeUtc,
    DateTimeOffset LastMonitorCycleUtc);
public sealed record PreVersionPage(PreVersionFile[] Items, string? Continuation);
public sealed record PreVersionFile(uint Version, string Path, string Name, uint Size);

// Stable string codes. Never infer success from a transport acknowledgement.
public static class OperationStates
{
    public const string Accepted = "Accepted";
    public const string Applied = "Applied";
    public const string Rejected = "Rejected";
    public const string Partial = "Partial";
    public const string Failed = "Failed";
    public const string Unknown = "Unknown";
}

public sealed record Operation(Guid OperationId, string State,
    AutoStartSetting? Setting, string? ReasonCode);
public sealed record AutoStartSetting(bool Enabled, long SettingsRevision);
public sealed record Cursor(Guid ServerEpoch, long Sequence);
public sealed record NamedItem(byte Id, string Name);
public enum ServiceActivity { Players, Connections, LogEvents }
public sealed record LogStatistics(long Accepted, long Rejected);
public sealed record ControlHostStatus(string Version, DateTimeOffset StartedAtUtc);

// Only safe status data crosses the operator boundary. The owner and authority stay on the host.
public sealed record AgentAutomation(Guid Version, bool Recovery, bool Maintenance,
    string? Hold = null, DateTimeOffset? RetryUtc = null);

public sealed record Service(uint Id, byte GroupId, byte TypeId, byte InstanceId,
    byte MachineId, string Name, uint StatusCode, string LinkState)
{
    // Null on servers predating preview.6. Management capability is not authorization.
    public AgentAutomation? Automation { get; init; }
    public bool? RestartEnabled { get; init; }
    public bool? RestartPersisted { get; init; }
    public string? ControlMode { get; init; }
    public bool AgentObserved { get; init; }
    public ServiceBinding? Binding { get; init; }
    public long? LinkGeneration { get; init; }
    public DateTimeOffset? ConnectedAtUtc { get; init; }
    public string? HostLabel { get; init; }
    public bool LocalMetrics { get; init; }
    public ServiceActivity Activity { get; init; }
}
public sealed record Snapshot(Cursor Cursor, AutoStartSetting AutoStart,
    NamedItem[] Groups, NamedItem[] Machines, NamedItem[] ServiceTypes,
    Service[] Services, Telemetry Latest);
public sealed record ServiceChange(Cursor Cursor, Service Service);
public sealed record AutoStartChange(Cursor Cursor, AutoStartSetting Setting);
public sealed record ResetNotice(Guid ServerEpoch, string ReasonCode);
public sealed record EndNotice(Guid SessionId, string ReasonCode);

public enum AgentLink { Offline, Synchronizing, Live, Delayed, Revoked, Unverified }
public enum AgentProcess { Unknown, Running, Stopped }
public sealed record AgentObservation(uint ServiceId, Guid NodeId, string NodeName,
    AgentLink Link, AgentProcess Process, DateTimeOffset? LastReportUtc)
{
    public Guid? RegisteredId { get; init; }
    public Guid? ControllableIdentity { get; init; }
    public bool SupportsReading { get; init; } = true;
    public int SampleAgeMs { get; init; }
}

// Samples may be coalesced. Their sequence is independent of state changes.
public sealed record Telemetry(Guid ServerEpoch, long SampleSequence,
    ServiceSample[] Services, MachineSample[] Machines)
{
    public DateTimeOffset? CapturedAtUtc { get; init; }
    public DateTimeOffset? LastMonitorCycleUtc { get; init; }
    public PolicyObservation? Observation { get; init; }
    public ControlHostStatus? Host { get; init; }
    public AgentObservation? Agent { get; init; }
    public AgentObservation[]? AgentServices { get; init; }
}
public sealed record ServiceSample(uint ServiceId, DateTimeOffset ReceivedAt,
    uint Sessions, uint Users, uint ActiveUsers, uint PeakUsers, DateTimeOffset? PeakAt,
    uint PingMs, uint StopCount, DateTimeOffset? LastStopAt)
{
    public long? LinkGeneration { get; init; }
    // World-only, optional for pre-preview.12 hosts. Empty means an explicitly empty registration list.
    public WorldMapRegistration[]? RegisteredMaps { get; init; }
    public LogStatistics? Log { get; init; }
}
public sealed record WorldMapRegistration(byte InstanceId, uint RegisteredPlayers, long RegistrationGeneration)
{
    public byte[]? Channels { get; init; }
}
public sealed record MachineSample(byte MachineId, DateTimeOffset ReceivedAt,
    uint Cpu, uint Memory, float Network);

// A plan is an opaque, single-use authorization to submit exactly the reviewed intent.
// ServiceId zero is reserved for the environment-wide AutoStart setting.
public sealed record ServiceActionQuery(Guid RequestId, uint ServiceId, string Action, bool? Enabled = null)
{
    public AgentTarget? Agent { get; init; }
    public Guid? RegisteredId { get; init; }
}
public sealed record ConfirmServiceAction(Guid RequestId, Guid OperationId, Guid PlanId);
public sealed record ServiceActionTarget(uint ServiceId, string Name, byte GroupId, uint StatusCode,
    bool Managed, bool RestartEnabled, bool RestartPersisted, bool Connected, long LinkGeneration,
    Guid Lifecycle, Guid? ProcessIdentity, uint? Users, DateTimeOffset? MeasuredAtUtc)
{
    public string? Container { get; init; }
    public ServiceActivity Activity { get; init; }
    public uint? Connections { get; init; }
}
public sealed record ServiceActionPlan(Guid PlanId, Guid ServerEpoch, DateTimeOffset ExpiresUtc,
    uint ServiceId, string Action, bool? Enabled, AutoStartSetting AutoStart, bool WholeGroup,
    ServiceActionTarget[] Targets, int StopTimeoutSeconds)
{
    public AgentTarget? Agent { get; init; }
    public AgentAutomation? Automation { get; init; }
    public bool Automatic { get; init; }
    // Assigned on acceptance. Previews and reports written before 0.4.0 have no step identities.
    public PlannedServiceStep[] PlannedSteps { get; init; } = [];
}
public sealed record PlannedServiceStep(Guid StepId, uint ServiceId, string Effect);
public sealed record ServiceActionStep(uint ServiceId, string Effect, bool Success, bool? Persisted)
{
    public Guid? StepId { get; init; }
}
public sealed record ServiceActionReport(Operation Result, ServiceActionPlan Plan, DateTimeOffset AcceptedUtc,
    DateTimeOffset ExecuteByUtc, DateTimeOffset? StartedUtc, ServiceActionStep[] Steps)
{
    // Optional on older hosts. The command receipt and subsequent observations are independent.
    public DateTimeOffset? CompletedUtc { get; init; }
    public Guid? ResultProcessIdentity { get; init; }
    public ServiceVerificationResult? Verification { get; init; }
    public bool? InstanceReserved { get; init; }
}
