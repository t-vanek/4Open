namespace FourOpen.Orchestrator.Contracts.V2;

// Additive, read-only telemetry. No value in this report grants permission or submits work.
public enum DependencyKind
{
    Requires = 1, Wants, After, Before, ConflictsWith, RequiresHealthy, RequiresRegistration, StopWith,
    WorldRestart
}
public enum CheckState { Unknown, Satisfied, Unmet, Missing, Cycle, Informational }
public enum Recommendation
{
    Unknown, Observe, WouldStart, Wait, Blocked, Degraded, Maintenance, CheckService, RepairSetting
}
public enum PolicyReason
{
    None, Stale, MonitorOnly, AutoStartOff, RestartOff, RestartNotSaved, InProgress, Cooldown,
    ConnectedWhileStopped, MissingResponse, Disconnected, Timeout, Cycle, Dependency, Maintenance,
    DependencyUnknown, WorldRestartDisabled, UnverifiedProcess
}
public sealed record DependencyCheck(uint TargetId, DependencyKind Kind, CheckState State);
public sealed record ServiceAdvice(uint ServiceId, Recommendation Recommendation, PolicyReason Reason,
    DependencyCheck[] Checks);
public sealed record PolicyObservation(long TopologySequence, ServiceAdvice[] Services, uint[] MissingSources);
