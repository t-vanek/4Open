namespace FourOpen.Orchestrator.Host;

internal static class ServiceSteps
{
    private static IEnumerable<(uint Id, string Effect)> Expected(ServiceActionPlan plan)
    {
        yield return (plan.ServiceId, plan.Action switch
        {
            "Reconnect" => "Disconnect",
            "RestartPolicy" => plan.Enabled == true ? "EnableRestart" : "DisableRestart",
            _ => plan.Action
        });
        if (plan.Action is "Start" or "Stop" && plan.Targets.Single(t => t.ServiceId == plan.ServiceId).Managed)
            foreach (var t in plan.Targets)
                yield return (t.ServiceId, plan.Action == "Start" ? "EnableRestart" : "DisableRestart");
    }

    internal static ServiceActionPlan Assign(ServiceActionPlan plan) => plan with
    {
        PlannedSteps = Expected(plan).Select(e => new PlannedServiceStep(Guid.NewGuid(), e.Id, e.Effect)).ToArray()
    };

    internal static bool Valid(ServiceActionPlan plan) =>
        plan.PlannedSteps is { Length: > 0 } steps && steps.All(s => s != null && s.StepId != Guid.Empty) &&
        steps.DistinctBy(s => s.StepId).Count() == steps.Length &&
        steps.Select(s => (s.ServiceId, s.Effect)).SequenceEqual(Expected(plan));

    internal static ServiceActionStep[] Identify(ServiceActionPlan plan, ServiceActionStep[] results)
    {
        var ids = plan.PlannedSteps.ToDictionary(s => (s.ServiceId, s.Effect), s => s.StepId);
        return results.Select(r => ids.Remove((r.ServiceId, r.Effect), out var id)
            ? r with { StepId = id } : throw new InvalidOperationException("Unexpected operation step.")).ToArray();
    }
}
