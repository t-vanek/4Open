namespace FourOpen.Admin.Client;

/// <summary>Notifications are never matched against pending requests.</summary>
public interface IAdminEvent : IAdminMessage;

public record SnapshotChanged(ClusterSnapshot Snapshot) : IAdminEvent;
public sealed record ServiceStatusChanged(ClusterSnapshot Snapshot, ServiceId ServiceId,
    ServiceStatus Previous, ServiceStatus Current) : SnapshotChanged(Snapshot);
public sealed record AutoStartChanged(ClusterSnapshot Snapshot, bool Enabled) : SnapshotChanged(Snapshot);
public sealed record ServiceSampleReceived(ClusterSnapshot Snapshot, ServiceId ServiceId,
    ServiceSample Sample) : SnapshotChanged(Snapshot);
public sealed record MachineSampleReceived(ClusterSnapshot Snapshot, byte MachineId,
    MachineSample Sample) : SnapshotChanged(Snapshot);

public interface IEventHandler<in T> where T : IAdminEvent
{
    ValueTask HandleAsync(T notification, CancellationToken cancellationToken);
}

/// <summary>Session-local, ordered subscriptions. Events are not replayed.</summary>
public interface IEventStream
{
    IEventSubscription Subscribe<T>(Func<T, CancellationToken, ValueTask> handler,
        int capacity = 64) where T : IAdminEvent;

    IEventSubscription Subscribe<T>(IEventHandler<T> handler, int capacity = 64) where T : IAdminEvent
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Subscribe<T>(handler.HandleAsync, capacity);
    }
}

/// <summary>Dispose stops delivery. DisposeAsync also waits for the callback unless invoked by that callback.</summary>
public interface IEventSubscription : IDisposable, IAsyncDisposable
{
    Task Completion { get; }
    Exception? Error { get; }
    long DroppedCount { get; }
}
