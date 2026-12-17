using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

// Keep the evidence for the affected map even after the command has left the pending queue.
internal sealed record RegistrationEvidence(DateTimeOffset At, bool Missing, Guid? Operation,
    bool Pending, long? WorldLink, long? PreviousGeneration);

public sealed class ConsoleService(ServiceRowViewModel row)
{
    public ServiceRowViewModel Row { get; } = row;
    internal ServiceTarget Target { get; } = row.Target;
    // A previous operation can retain evidence after the live World report expires.
    internal bool HasCurrentRegistrationReport { get; set; }
    internal RegistrationEvidence? Registration { get; set; }
    internal Guid? PendingRegistration => Registration is { Missing: true } issue ? issue.Operation : null;
    internal Guid? PendingAction { get; set; }
    internal DateTimeOffset? StoppedAt { get; set; }
    internal DateTimeOffset? ProcessMeasured { get; set; }
    internal bool Live { get; set; }
    internal string RegistrationState => !Live ? "UNKNOWN" :
        Registration is { Pending: true, Missing: true } ? "PENDING" :
        !HasCurrentRegistrationReport || Registration == null ? "UNKNOWN" :
        Registration.Missing ? "MISSING" : "CONFIRMED";
    internal bool Missing => RegistrationState == "MISSING";
    internal string? AffectedMap { get; set; }
    internal bool NeedsAttention => StoppedAt != null || Missing || AffectedMap != null || Row.HasIssue || Row.Caution || Row.Outage;
    internal string Status => !Live ? "UNKNOWN" :
        PendingAction != null || Registration is { Pending: true, Missing: true } ? "PENDING" :
        StoppedAt != null ? "STOPPED" :
        Row.Outage ? "FAILED" :
        Row.Health.Process == ServiceStatus.Stopped ? "STOPPED" :
        NeedsAttention ? "DEGRADED" :
        Row.Transition ? "PENDING" :
        Row.Operational ? "READY" :
        Row.Health.Process == ServiceStatus.Running ? "RUNNING" : "UNKNOWN";

    internal string Explanation => !Live ? "No current measurement" :
        RegistrationState == "PENDING" ? "Waiting for World registration" : StoppedAt != null ? "Patch check reported a stopped process" :
        Missing ? "World registration missing" :
        AffectedMap != null ? $"{AffectedMap} registration missing" :
        Row.Issue is { } issue ? TerminalHealth.Issue(issue.Problem.Code) :
        PendingAction != null ? "Operation in progress" :
        Row.InMaintenance ? "Maintenance" : Row.Transition ? "Waiting for a fresh response" :
        Status == "RUNNING" ? "Readiness not verified" : Status == "UNKNOWN" ? "No current measurement" : "";
}

internal static class TerminalHealth
{
    internal static string Issue(ServiceIssueCode code) => code switch
    {
        ServiceIssueCode.Disconnected => "Connection lost",
        ServiceIssueCode.Timeout => "Response timed out",
        ServiceIssueCode.ConnectedWhileStopped => "Process stopped with an active connection",
        ServiceIssueCode.Cycle => "Circular dependency",
        ServiceIssueCode.UnverifiedProcess => "Process identity not verified",
        ServiceIssueCode.MissingDependency => "Required service missing",
        ServiceIssueCode.Conflict => "Conflicting service state",
        ServiceIssueCode.Dependency => "Required service unavailable",
        ServiceIssueCode.PlayerMismatch => "Player counts disagree",
        ServiceIssueCode.RestartNotSaved => "Restart policy not saved",
        ServiceIssueCode.ContainerStopped => "Container stopped",
        ServiceIssueCode.WorldRestartDisabled => "World restart disabled",
        ServiceIssueCode.ProcessStopped => "Process stopped",
        ServiceIssueCode.OptionalDependency => "Optional service unavailable",
        ServiceIssueCode.RegistrationMissing => "World registration missing",
        ServiceIssueCode.AgentUnavailable => "Agent unavailable",
        ServiceIssueCode.AgentStopped => "Agent reports a stopped process",
        _ => "Check service details"
    };

    internal static string Readiness(ServiceReadiness? readiness) => readiness switch
    {
        ServiceReadiness.ProcessOnly => "RUNNING",
        null or ServiceReadiness.Unverified => "UNKNOWN",
        _ => readiness.Value.ToString().ToUpperInvariant()
    };

    internal static string Execution(string state) => state switch
    {
        "Applied" => "COMPLETED", "Accepted" or "Odesílám" => "PENDING",
        "Ověřuji výsledek" or "Unverified" => "UNKNOWN", _ => state.ToUpperInvariant()
    };

    internal static string Check(ServiceVerificationCheck step) => (step.Kind, step.State) switch
    {
        (VerificationKind.Registration, VerificationState.Missing) => "New registration missing",
        (VerificationKind.Registration, VerificationState.Confirmed) => "Registration confirmed",
        (VerificationKind.Process, VerificationState.Confirmed) => "Process state confirmed",
        (VerificationKind.Response, VerificationState.Confirmed) => "New connection responded",
        _ => $"{step.Kind} · {step.State.ToString().ToUpperInvariant()}"
    };

    internal static string Summary(ServiceReadiness state) => state switch
    {
        ServiceReadiness.Ready => "All checks passed.",
        ServiceReadiness.Pending => "Waiting for verification.",
        ServiceReadiness.ProcessOnly => "Process running. Readiness not verified.",
        ServiceReadiness.Stopped => "Service stopped.",
        ServiceReadiness.Degraded => "Service degraded. Check dependencies.",
        ServiceReadiness.Failed => "Verification failed.",
        _ => "Readiness unknown."
    };
}

public sealed partial class OperationsConsole
{
    private void UpdateRegistration(ConsoleService item, RegistrationEvidence evidence)
    {
        var old = item.Registration;
        if (old != null && (old.At > evidence.At || old.At == evidence.At && old.Operation != evidence.Operation &&
            old.Operation != null && evidence.Operation == null)) return;
        item.Registration = evidence;
        if (old is { Missing: true, Operation: Guid operation } && !evidence.Missing)
            ResolveRegistration(operation, item.Target.Id, evidence.At);
    }

    private void ObserveRegistration(MonitoringFrame frame, ConsoleService item)
    {
        item.HasCurrentRegistrationReport = false;
        if (!item.Row.IsMap || !frame.Services.TryGetValue(item.Target.Id, out var map)) return;
        var worlds = frame.Services.Values.Where(x => x.GroupId == map.GroupId &&
            x.TypeId == (byte)InstanceServiceKind.World).Take(2).ToArray();
        if (worlds is not [var world]) return;
        var registration = MapRegistration.Read(frame, map, world);
        if (registration.State == CheckState.Unknown) return;
        var sample = frame.Samples[world.Id];
        if (map.StatusCode == 1 || map.Automation?.Maintenance == true) return;
        item.HasCurrentRegistrationReport = true;
        var previous = item.Registration;
        var measured = sample.ReceivedAt - TimeSpan.FromMilliseconds(sample.PingMs);
        if (previous != null && measured <= previous.At) return;
        bool missing = registration.State == CheckState.Unmet || previous is { Missing: true, PreviousGeneration: long generation } &&
            previous.WorldLink == world.LinkGeneration && registration.Generation == generation;
        UpdateRegistration(item, missing && previous is { Missing: true } ? previous with { At = measured } :
            new(measured, missing, null, false, world.LinkGeneration, null));
    }
}
