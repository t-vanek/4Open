using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Client;

public sealed record ServiceOperationProgress(Guid OperationId, uint ServiceId, string CommandState,
    DateTimeOffset AcceptedUtc, DateTimeOffset? StartedUtc, DateTimeOffset? CompletedUtc,
    ServiceVerificationResult? Verification, bool Reserved)
{
    public bool Pending => CommandState == "Accepted" || Verification?.Readiness == ServiceReadiness.Pending;
    public bool RequiresReview => CommandState == "Unknown" && Reserved;
    public bool RequiresAttention => CommandState is "Rejected" or "Failed" or "Unknown" or "Partial" ||
        Verification?.Readiness is ServiceReadiness.Degraded or ServiceReadiness.Unverified or ServiceReadiness.Failed;
}

/// <summary>Separate the original receipt from operational readiness. Historical reads never infer past health.</summary>
public static class ServiceReadinessEvaluator
{
    public static ServiceOperationProgress Evaluate(ServiceActionReport report, MonitoringFrame frame,
        bool observeLive = false, ServiceVerificationScope? scope = null)
    {
        var plan = report.Plan;
        var id = report.Result.OperationId;
        ServiceOperationProgress Result(ServiceVerificationResult? check = null) =>
            new(id, plan.ServiceId, report.Result.State, report.AcceptedUtc, report.StartedUtc,
                report.CompletedUtc, check, report.InstanceReserved == true);
        ServiceOperationProgress Status(ServiceReadiness status) =>
            Result(new(id, plan.ServiceId, status, [], frame.ServerNow));

        if (report.Result.State != "Applied" || plan.Action is not ("Start" or "Stop" or "Restart" or "Reconnect"))
            return Result();
        if (report.Verification is { } stored)
            return stored.OperationId == id && stored.ServiceId == plan.ServiceId
                ? Result(stored) : Status(ServiceReadiness.Unverified);

        // A pre-0.6.3 agent receipt lacks the exact post-command identity. Do not equate any newer
        // process with the one that answered this command. Preserve old reports as command receipts.
        if (!observeLive) return Result();
        if (plan.Agent != null && !report.ResultProcessIdentity.HasValue) return Status(ServiceReadiness.Unverified);
        var issued = report.StartedUtc ?? report.AcceptedUtc;
        var deadline = (report.CompletedUtc ?? issued) + ServiceVerificationPolicy.Timeout;
        if (frame.Source != MonitoringSource.Live)
            return Status(frame.ServerNow < deadline ? ServiceReadiness.Pending : ServiceReadiness.Unverified);
        if (!frame.Services.TryGetValue(plan.ServiceId, out var service) || plan.ServerEpoch != frame.Cursor.ServerEpoch)
            return Status(ServiceReadiness.Unverified);
        if (scope == null && plan.Action != "Reconnect" &&
            service.TypeId is (byte)InstanceServiceKind.Map or (byte)InstanceServiceKind.World)
            return Status(ServiceReadiness.Unverified);
        scope ??= ServiceVerificationPolicy.Capture(service, frame.Services.Values, frame.Samples, frame.ServerNow);
        // An observation made after submission cannot supply a previous Map registration.
        if (plan.Action == "Reconnect") scope = scope with { Maps = [] };
        return Result(ServiceVerificationPolicy.Evaluate(id, plan, scope, issued, deadline, report.ResultProcessIdentity,
            frame.Cursor.ServerEpoch, frame.Services, frame.Samples, frame.AgentFor(service), frame.ServerNow));
    }
}
