using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Orchestrator.Planning;

// Counts fluctuate independently of identity. All other fields, including lifecycle,
// connection generation, container name and owned process identity, must still match.
internal static class PlanGuard
{
    private static ServiceActionTarget Identity(ServiceActionTarget value) =>
        value with { Users = null, Connections = null, MeasuredAtUtc = null };

    internal static bool Matches(ServiceActionPlan expected, ServiceActionPlan? current)
    {
        if (current == null || current.ServerEpoch != expected.ServerEpoch || current.AutoStart != expected.AutoStart ||
            current.ServiceId != expected.ServiceId || current.Action != expected.Action || current.Enabled != expected.Enabled ||
            current.WholeGroup != expected.WholeGroup || current.StopTimeoutSeconds != expected.StopTimeoutSeconds ||
            current.Targets.Length != expected.Targets.Length) return false;

        for (int i = 0; i < expected.Targets.Length; i++)
        {
            var before = expected.Targets[i];
            var after = current.Targets[i];
            if (Identity(before) != Identity(after) || OperationImpact.RequiresNewPreview(expected.Action,
                OperationImpact.Count(before), OperationImpact.Count(after))) return false;
        }
        return true;
    }

    internal static bool Conflicts(ServiceActionPlan a, ServiceActionPlan b) =>
        a.ServiceId == 0 || b.ServiceId == 0 || a.ServiceId == b.ServiceId ||
        (a.WholeGroup || b.WholeGroup) && a.Targets[0].GroupId == b.Targets[0].GroupId;
}
