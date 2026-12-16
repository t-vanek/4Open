using FourOpen.Orchestrator.Core.Control;

namespace FourOpen.Orchestrator.Host;

// Called only after final revalidation in the same mailbox callback. The process driver
// and Docker helper retain their own last-moment checks of the specific instance.
internal static class ServiceExecution
{
    internal static TimeSpan ExecutionTimeout(ServiceActionPlan plan) =>
        TimeSpan.FromSeconds(Math.Clamp(plan.StopTimeoutSeconds, 0, 600) + 30);

    internal static Task<ServiceActionStep[]> Begin(ControlService worker, ServiceActionPlan plan,
        DockerControl? docker = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var service = worker.State.FindService(plan.ServiceId) ?? throw new InvalidOperationException();
        var target = plan.Targets.Single(t => t.ServiceId == service.Id);
        if (service.ObservationOnly || target.Lifecycle != service.Lifecycle ||
            target.LinkGeneration != service.LinkGeneration || target.Managed != (service.Process != null))
            throw new InvalidOperationException("The selected instance has changed.");

        if (plan.Action == "Reconnect")
            return Task.FromResult<ServiceActionStep[]>([new(service.Id, "Disconnect", worker.Reconnect(service.Id), null)]);
        if (target.Container != null && !target.Managed && docker != null)
            return docker.Apply(plan, token);
        if (!target.Managed || target.Container != null)
            throw new InvalidOperationException("No local driver for this target.");
        return Local(worker, service, plan, target.ProcessIdentity);
    }

    private static async Task<ServiceActionStep[]> Local(ControlService worker, ServiceInstance service,
        ServiceActionPlan plan, Guid? identity)
    {
        var id = service.Id;
        if (plan.Action == "RestartPolicy" && plan.Enabled is bool enabled)
        {
            bool changed = worker.ChangeRestart(service, enabled);
            return [new(id, enabled ? "EnableRestart" : "DisableRestart", changed,
                changed ? service.RestartPersisted : null)];
        }
        bool start = plan.Action switch
        {
            "Start" => true,
            "Stop" => false,
            _ => throw new InvalidOperationException("Unsupported local action.")
        };
        var effect = await worker.ExecuteProcess(service, start, identity);
        return [new(id, plan.Action, effect.Success, null), .. effect.Writes.Select(w =>
            new ServiceActionStep(w.ServiceId, start ? "EnableRestart" : "DisableRestart", true, w.Persisted))];
    }
}
