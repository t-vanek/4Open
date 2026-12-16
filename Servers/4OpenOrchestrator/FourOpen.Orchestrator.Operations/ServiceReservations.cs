using System.Text.Json;
using FourOpen.Orchestrator.Core.Control;
using Microsoft.EntityFrameworkCore;

namespace FourOpen.Orchestrator.Host;

public static class ServiceReservations
{
    internal static ServiceReservation[] For(Guid actor, Guid operation, ServiceActionPlan plan)
    {
        if (plan.ServiceId == 0) return [];
        ServiceReservation Row(long resource) => new()
        {
            OperatorId = actor, OperationId = operation, ResourceId = resource,
            GroupId = plan.Targets[0].GroupId, WholeGroup = plan.WholeGroup
        };
        var rows = plan.Targets.Select(t => Row(t.ServiceId)).ToList();
        if (plan.Action != "Reconnect" && plan.Targets.Any(t => t.Container != null))
            rows.Add(Row(ServiceReservation.DockerHelper));
        return rows.ToArray();
    }

    internal static bool Conflicts(ServiceActionPlan plan, IReadOnlyCollection<ServiceReservation> held)
    {
        if (held.Count == 0) return false;
        if (plan.ServiceId == 0) return true;
        var ids = For(Guid.Empty, Guid.Empty, plan).Select(r => r.ResourceId).ToHashSet();
        return held.Any(r => r.ResourceId == ServiceReservation.EnvironmentHold || ids.Contains(r.ResourceId) ||
            (plan.WholeGroup || r.WholeGroup) && r.GroupId == plan.Targets[0].GroupId);
    }

    internal static void Publish(AutoStartGate gate, IReadOnlyCollection<ServiceReservation> rows, bool global = false) =>
        gate.Publish(global || rows.Any(r => r.ResourceId == ServiceReservation.EnvironmentHold),
            rows.Where(r => r.ResourceId > 0).Select(r => checked((uint)r.ResourceId)),
            rows.Where(r => r.WholeGroup).Select(r => r.GroupId));

    internal static bool Owns(Dispatch job, ServiceActionPlan plan, List<ServiceReservation> rows)
    {
        var expected = For(job.OperatorId, job.OperationId, plan);
        return expected.Length == rows.Count && expected.All(e => rows.Any(r =>
            r.OperatorId == e.OperatorId && r.OperationId == e.OperationId && r.ResourceId == e.ResourceId &&
            r.WholeGroup == e.WholeGroup && r.GroupId == e.GroupId));
    }

    internal static ServiceActionPlan? Read(Dispatch job, ServiceActionRecord record)
    {
        try
        {
            var plan = JsonSerializer.Deserialize<ServiceActionPlan>(record.PlanJson);
            if (plan == null || plan.PlanId != record.PlanId || plan.ServiceId == 0 ||
                plan.ServiceId != job.ServiceId || plan.Action != job.Action || plan.Targets is not { Length: > 0 } ||
                plan.Targets.Any(t => t == null || t.ServiceId == 0) ||
                plan.Targets.DistinctBy(t => t.ServiceId).Count() != plan.Targets.Length ||
                !plan.Targets.Any(t => t.ServiceId == plan.ServiceId)) return null;
            return plan;
        }
        catch (JsonException) { return null; }
    }

    // Only the offline host CLI can release an uncertain outcome. Preserve its receipt and step history.
    public static async Task ReleaseChecked(ControlDb db, Guid actor, Guid operation)
    {
        var receipt = await db.Receipts.FindAsync(actor, operation);
        if (receipt?.State != OperationStates.Unknown ||
            await db.Dispatches.AnyAsync(d => d.OperatorId == actor && d.OperationId == operation))
            throw new InvalidOperationException("Only a completed Unknown operation can be reviewed.");
        var rows = await db.ServiceReservations.Where(r => r.OperatorId == actor && r.OperationId == operation).ToListAsync();
        if (rows.Count == 0) throw new InvalidOperationException("No reservation for this operation.");
        db.ServiceReservations.RemoveRange(rows);
        db.Audit.Add(new(null, $"ReleaseReservation/{actor:D}", "OperatorChecked", operationId: operation));
        await db.SaveChangesAsync();
    }
}
