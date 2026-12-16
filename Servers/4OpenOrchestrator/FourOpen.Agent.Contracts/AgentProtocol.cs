namespace FourOpen.Agent.Contracts;

// Process control is negotiated separately. Observation-only peers remain compatible.
public static class AgentProtocol
{
    public const int Version = 1;
    public const int MaxServices = 256;
    public static uint Address(byte group, byte kind, byte number) => (uint)(group << 16 | kind << 8 | number);
    public const uint Patch = 1281;
    public const int ReportMs = 2000;
    public const int FreshMs = 5000;
    public const int ExpiresMs = 10000;
    public const string Path = "/agents/v1";
}

public sealed record AgentHello(int ProtocolVersion, string EnvironmentId, Guid NodeId, Guid BootId, string AgentVersion)
{
    // Absent on observation-only installations without a durable journal.
    public Guid? JournalId { get; init; }
    public bool SupportsRegistration { get; init; }
    public bool SupportsProcessControl { get; init; }
    public bool SupportsInventory { get; init; }
}
// An assignment is issued by the host. A process restart does not change the service identity.
public sealed record AgentRegistration(Guid InstanceId, string EnvironmentId, long Revision, Guid PatchId)
{
    public bool Matches(AgentHello hello) => InstanceId == hello.NodeId && EnvironmentId == hello.EnvironmentId &&
        Revision > 0 && PatchId != Guid.Empty;
}

// Local address is scoped to one installation. Never accept a container name from the network.
public sealed record ServiceAssignment(Guid Id, uint Address);

public sealed record AgentSession(Guid ServerEpoch, Guid SessionId, long BindingRevision, int ReportEveryMs, int ExpiresAfterMs)
{
    public bool AllowProcessControl { get; init; }
    public bool AcceptInfrastructure { get; init; }
    public ServiceAssignment[]? Assignments { get; init; }
    public AgentRegistration? Registration { get; init; }
}
public enum ObservedState { Unknown, Running, Stopped }
public sealed record ServiceReading(uint ServiceId, ObservedState State, Guid? InstanceIdentity, int SampleAgeMs)
{
    public Guid? RegisteredId { get; init; }
}
public enum JournalHealth { NotReported, Disabled, Readable, Unavailable }
public sealed record AgentFrame(Guid SessionId, long BindingRevision, long Sequence, ServiceReading[] Services)
{
    public InfrastructureReading? Infrastructure { get; init; }
    public JournalHealth Journal { get; init; }
    public AgentRegistration? Registration { get; init; }
}

// Durations and ages are monotonic. No interface names, filesystem paths or IPs cross the wire.
public sealed record InfrastructureReading(string Platform, string SystemVersion, string Architecture,
    bool InContainer, int AvailableProcessors, long UptimeSeconds, double? CpuPercent,
    long? TotalMemoryBytes, long? AvailableMemoryBytes, long? VolumeBytes, long? FreeVolumeBytes,
    long? ReceiveBytesPerSecond, long? SendBytesPerSecond, int AgeMs);

public interface IAgentHubV1
{
    Task<AgentSession> Open(AgentHello hello);
    Task Report(AgentFrame snapshot);
}
