using FourOpen.Orchestrator.Core.Control;

namespace FourOpen.Orchestrator.Core.Ops;

public readonly record struct ProcessReading(uint? Status, Guid? Identity);

/// <summary>Lifecycle operations for configured local server processes.</summary>
public interface IServiceController
{
    bool Start(ServiceInstance svc);
    Task<bool> StopAsync(ServiceInstance svc, CancellationToken cancellationToken = default);
    /// <summary>Process state, or null for a peer not managed by this controller.</summary>
    uint? GetStatus(ServiceInstance svc);
    // Only controllers able to identify a specific running instance can offer a guarded stop.
    Guid? GetProcessIdentity(ServiceInstance svc) => null;
    // A controller with concurrent lifecycle changes must read both under its ownership lock.
    ProcessReading ObserveProcess(ServiceInstance service) => new(GetStatus(service), GetProcessIdentity(service));
    Task<bool> StopOwnedAsync(ServiceInstance svc, Guid identity, CancellationToken token)
        => GetProcessIdentity(svc) == identity ? StopAsync(svc, token) : Task.FromResult(false);
    bool? GetRestartIntent(ServiceInstance svc) => null;
    void SetRestartIntent(ServiceInstance svc, bool enabled) { }
}
