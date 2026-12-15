using System.Collections.Immutable;

namespace FourOpen.Admin.Client;

public sealed record ControlEndpoint(string Host, int Port = 3615);
// Value zero was the retired status-tool login. Never upgrade it implicitly.
public enum LoginMode { Operator = 1 }
public enum AdminRole : byte
{
    All = 1, Control, User, Service, GmLevel1, GmLevel2, GmLevel3
}
public sealed record SessionInfo(LoginMode Mode, AdminRole Role, uint? ManagerId);
public readonly record struct ServiceId(uint Value);
public sealed record ServiceInfo(ServiceId Id, byte GroupId, byte TypeId,
    byte InstanceId, byte MachineId, string Name, uint StatusCode)
{
    public ServiceStatus Status => (ServiceStatus)StatusCode;
}
public sealed record ServiceSample(uint Sessions, uint Users, uint ActiveUsers,
    uint PeakUsers, DateTimeOffset? PeakAt, uint PingMs, uint StopCount,
    DateTimeOffset? LastStopAt, DateTimeOffset ReceivedAt);
public sealed record MachineSample(uint Cpu, uint Memory, float Network,
    DateTimeOffset ReceivedAt);
public sealed record ClusterSnapshot(
    long Revision, DateTimeOffset StatusReceivedAt, bool AutoStart,
    ImmutableDictionary<byte, string> Groups,
    ImmutableDictionary<byte, string> Machines,
    ImmutableDictionary<byte, string> ServiceTypes,
    ImmutableDictionary<ServiceId, ServiceInfo> Services,
    ImmutableDictionary<ServiceId, ServiceSample> ServiceSamples,
    ImmutableDictionary<byte, MachineSample> MachineSamples);

public interface IAdminClient
{
    Task<IAdminSession> ConnectAsync(ControlEndpoint endpoint, string userName, ReadOnlyMemory<char> password,
        CancellationToken cancellationToken = default) =>
        ConnectAsync(endpoint, userName, password, LoginMode.Operator, cancellationToken);

    Task<IAdminSession> ConnectAsync(ControlEndpoint endpoint,
        string userName, ReadOnlyMemory<char> password, LoginMode mode,
        CancellationToken cancellationToken = default);
}

public interface IAdminSession : IAsyncDisposable
{
    SessionDiagnostics Diagnostics => throw new NotSupportedException("Session has no diagnostics.");
    IEventStream Events => throw new NotSupportedException("Session has no event stream.");
    IRequestDispatcher Requests => throw new NotSupportedException("Session has no request dispatcher.");
    SessionInfo Info { get; }
    ClusterSnapshot Current { get; }
    Task<SessionEnd> Completion { get; }
    ClusterSnapshot? LiveSnapshot => Completion.IsCompleted ? null : Current;
    Task<ClusterSnapshot> RefreshServicesAsync(
        CancellationToken cancellationToken = default);
    IAsyncEnumerable<ClusterSnapshot> WatchAsync(
        CancellationToken cancellationToken = default);
}

public enum SessionEnd { Disposed, RemoteClosed, TransportError, ProtocolError, Timeout }
