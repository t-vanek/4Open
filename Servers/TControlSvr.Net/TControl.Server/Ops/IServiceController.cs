using TControl.Server.Control;

namespace TControl.Server.Ops;

/// <summary>Lifecycle operations for configured local server processes.</summary>
public interface IServiceController
{
    bool Start(ServiceInstance svc);
    Task<bool> StopAsync(ServiceInstance svc, CancellationToken cancellationToken = default);
    /// <summary>Process state, or null for a peer not managed by this controller.</summary>
    uint? GetStatus(ServiceInstance svc);
    // Only controllers able to identify a specific running instance can offer a guarded stop.
    Guid? GetProcessIdentity(ServiceInstance svc) => null;
    Task<bool> StopOwnedAsync(ServiceInstance svc, Guid identity, CancellationToken token)
        => GetProcessIdentity(svc) == identity ? StopAsync(svc, token) : Task.FromResult(false);
    bool? GetRestartIntent(ServiceInstance svc) => null;
    void SetRestartIntent(ServiceInstance svc, bool enabled) { }
}
