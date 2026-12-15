// Authenticate the hub connection before OpenSession. Derive operator identity
// and effective permissions on the server. Never serialize the entire session to logs.
using System;
using System.Threading.Tasks;

namespace FourOpen.Control.Contracts.V2;

public interface IAdminHubV2
{
    Task<Reply<OpenedSession>> OpenSession(OpenSessionRequest request);
    Task<Reply<ItemSearchResult>> FindItems(FindItemsQuery request);
    Task<Reply<AnnouncementPreview>> PreviewAnnouncement(PreviewAnnouncementQuery request);
    Task<Reply<GameOperation>> SendAnnouncement(SendAnnouncementCommand request);
    Task<Reply<GameOperation>> GetGameOperation(OperationQuery request);
    Task<Reply<Snapshot>> GetSnapshot(Query request);
    Task<Reply<AuditPage>> GetAudit(AuditQuery request);
    Task<Reply<Health>> Probe(Query request);
    Task<Reply<PreVersionPage>> GetPreVersions(PreVersionQuery request);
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
    Guid? PreviousSessionId, byte[]? ResumeProof);
public sealed record OpenedSession(Guid SessionId, long Generation,
    string[] Permissions, byte[] ResumeProof, Snapshot InitialState);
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
    public const string Failed = "Failed";
    public const string Unknown = "Unknown";
}

public sealed record Operation(Guid OperationId, string State,
    AutoStartSetting? Setting, string? ReasonCode);
public sealed record AutoStartSetting(bool Enabled, long SettingsRevision);
public sealed record Cursor(Guid ServerEpoch, long Sequence);
public sealed record NamedItem(byte Id, string Name);
public sealed record Service(uint Id, byte GroupId, byte TypeId, byte InstanceId,
    byte MachineId, string Name, uint StatusCode, string LinkState);
public sealed record Snapshot(Cursor Cursor, AutoStartSetting AutoStart,
    NamedItem[] Groups, NamedItem[] Machines, NamedItem[] ServiceTypes,
    Service[] Services, Telemetry Latest);
public sealed record ServiceChange(Cursor Cursor, Service Service);
public sealed record AutoStartChange(Cursor Cursor, AutoStartSetting Setting);
public sealed record ResetNotice(Guid ServerEpoch, string ReasonCode);
public sealed record EndNotice(Guid SessionId, string ReasonCode);

// Samples may be coalesced. Their sequence is independent of state changes.
public sealed record Telemetry(Guid ServerEpoch, long SampleSequence,
    ServiceSample[] Services, MachineSample[] Machines);
public sealed record ServiceSample(uint ServiceId, DateTimeOffset ReceivedAt,
    uint Sessions, uint Users, uint ActiveUsers, uint PeakUsers, DateTimeOffset? PeakAt,
    uint PingMs, uint StopCount, DateTimeOffset? LastStopAt);
public sealed record MachineSample(byte MachineId, DateTimeOffset ReceivedAt,
    uint Cpu, uint Memory, float Network);
