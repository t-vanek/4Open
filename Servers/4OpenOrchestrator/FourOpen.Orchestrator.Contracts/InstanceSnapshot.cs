namespace FourOpen.Orchestrator.Contracts.V2;

// A point-in-time read in the current authenticated scope. Times use the Orchestrator clock.
public sealed record InstanceSnapshot(InstanceInventory Instance, AgentObservation Agent, string? AgentVersion,
    ControlHostStatus? Orchestrator, DateTimeOffset CapturedAtUtc, InfrastructureSample? Infrastructure);

// CPU and memory are system counters visible to the agent. Volume is the agent data filesystem.
// Rates are for active non-loopback interfaces visible to this agent. Missing metrics stay null.
public sealed record InfrastructureSample(DateTimeOffset MeasuredAtUtc, DateTimeOffset ExpiresAtUtc,
    string Platform, string SystemVersion, string Architecture, bool InContainer, int AvailableProcessors,
    long UptimeSeconds, double? CpuPercent, long? TotalMemoryBytes, long? AvailableMemoryBytes,
    long? VolumeBytes, long? FreeVolumeBytes, long? ReceiveBytesPerSecond, long? SendBytesPerSecond);

// The operational view and the short-lived infrastructure reading have different refresh intervals.
public sealed record InstanceOverview(InstanceInventory Instance, AgentObservation Agent, string? AgentVersion,
    ControlHostStatus? Orchestrator, DateTimeOffset CapturedAtUtc)
{
    public static InstanceOverview From(InstanceSnapshot value) =>
        new(value.Instance, value.Agent, value.AgentVersion, value.Orchestrator, value.CapturedAtUtc);
}

public sealed record InfrastructureOverview(string EnvironmentId, AgentObservation Agent,
    DateTimeOffset CapturedAtUtc, InfrastructureSample? Sample)
{
    public InfrastructureSample? Current(DateTimeOffset now) =>
        Agent.Link == AgentLink.Live && Sample is { } s && s.MeasuredAtUtc <= CapturedAtUtc &&
        s.MeasuredAtUtc <= now.AddSeconds(1) && s.ExpiresAtUtc > CapturedAtUtc && s.ExpiresAtUtc > now &&
        s.ExpiresAtUtc - s.MeasuredAtUtc <= TimeSpan.FromSeconds(5) ? s : null;
}
