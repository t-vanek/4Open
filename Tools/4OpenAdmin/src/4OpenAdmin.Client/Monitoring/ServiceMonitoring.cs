using System.Collections.Immutable;
using FourOpen.Control.Contracts.V2;
using Sample = FourOpen.Control.Contracts.V2.ServiceSample;

namespace FourOpen.Admin.Client;

public interface IServiceMonitoring
{
    MonitoringFrame ReadMonitoring();
    Task<Health> ProbeAsync(CancellationToken token = default);
    Task<ClusterSnapshot> RefreshServicesAsync(CancellationToken token = default);
}

public interface IDesktopAdminSession : IGameAdminSession, IServiceMonitoring { }

public enum MonitoringSource { Synchronizing, Live, Delayed, Offline }
public enum ServiceResponse { Healthy, Waiting, NoData, Timeout, Disconnected, Unverified }

/// <summary>One consistent read. Times use the TControl clock, not the workstation wall clock.</summary>
public sealed record MonitoringFrame(MonitoringSource Source, long Generation, Cursor Cursor,
    long SampleSequence, DateTimeOffset ServerNow, DateTimeOffset CapturedAt, DateTimeOffset? LastCycle,
    AutoStartSetting AutoStart, ImmutableDictionary<byte, string> Groups,
    ImmutableDictionary<byte, string> Machines, ImmutableDictionary<byte, string> Types,
    ImmutableDictionary<uint, Service> Services, ImmutableDictionary<uint, Sample> Samples)
{
    public ImmutableDictionary<byte, FourOpen.Control.Contracts.V2.MachineSample> MachineSamples { get; init; }
        = ImmutableDictionary<byte, FourOpen.Control.Contracts.V2.MachineSample>.Empty;
    public ImmutableDictionary<uint, ServiceAdvice> Advice { get; init; } = ImmutableDictionary<uint, ServiceAdvice>.Empty;
    public ImmutableArray<uint> MissingPolicySources { get; init; } = [];
    public bool HasObservation { get; init; }

    internal static MonitoringFrame Create(Snapshot state, long generation, DateTimeOffset received)
    {
        // Topology and telemetry travel independently. Never attach a decision to a different snapshot.
        var observation = state.Latest.Observation;
        if (state.Cursor.ServerEpoch != state.Latest.ServerEpoch ||
            observation?.TopologySequence != state.Cursor.Sequence) observation = null;
        return new(MonitoringSource.Synchronizing, generation, state.Cursor, state.Latest.SampleSequence,
            received, state.Latest.CapturedAtUtc ?? received, state.Latest.LastMonitorCycleUtc, state.AutoStart,
            state.Groups.ToImmutableDictionary(x => x.Id, x => x.Name),
            state.Machines.ToImmutableDictionary(x => x.Id, x => x.Name),
            state.ServiceTypes.ToImmutableDictionary(x => x.Id, x => x.Name),
            state.Services.ToImmutableDictionary(x => x.Id),
            state.Latest.Services.ToImmutableDictionary(x => x.ServiceId))
        {
            MachineSamples = state.Latest.Machines.ToImmutableDictionary(x => x.MachineId),
            HasObservation = observation != null,
            Advice = observation?.Services.ToImmutableDictionary(x => x.ServiceId) ?? ImmutableDictionary<uint, ServiceAdvice>.Empty,
            MissingPolicySources = observation?.MissingSources.ToImmutableArray() ?? []
        };
    }
}

public readonly record struct ServiceHealth(ServiceStatus Process, ServiceResponse Response, bool IsProblem);

public static class ServiceHealthEvaluator
{
    public static readonly TimeSpan ResponseLimit = TimeSpan.FromSeconds(60);

    // Evaluate the snapshot as of its capture when offline. Callers must mark the entire view as historical.
    public static ServiceHealth Evaluate(MonitoringFrame frame, Service service)
    {
        var process = service.ControlMode is "Managed" or "Docker" && Enum.IsDefined((ServiceStatus)service.StatusCode)
            ? (ServiceStatus)service.StatusCode : ServiceStatus.Unmanaged;
        var now = frame.Source == MonitoringSource.Live ? frame.ServerNow : frame.CapturedAt;
        frame.Samples.TryGetValue(service.Id, out var sample);
        ServiceResponse response;
        if (service.LinkState == "Disconnected") response = ServiceResponse.Disconnected;
        else if (service.LinkState != "Connected" || service.LinkGeneration == null)
            response = ServiceResponse.Unverified;
        else if (sample != null && sample.LinkGeneration == service.LinkGeneration &&
            (service.ConnectedAtUtc == null || sample.ReceivedAt >= service.ConnectedAtUtc))
        {
            var age = now - sample.ReceivedAt;
            response = age < TimeSpan.FromSeconds(-1) ? ServiceResponse.Unverified :
                age > ResponseLimit ? ServiceResponse.Timeout : ServiceResponse.Healthy;
        }
        else if (service.ConnectedAtUtc is not { } since) response = ServiceResponse.NoData;
        else response = now - since > ResponseLimit ? ServiceResponse.Timeout : ServiceResponse.Waiting;

        bool issue = process switch
        {
            ServiceStatus.Stopped => true, // Restart intent is unknown. Show for review, not as a confirmed crash.
            ServiceStatus.Running or ServiceStatus.Unmanaged =>
                response is ServiceResponse.Timeout or ServiceResponse.Disconnected,
            _ => false
        };
        return new(process, response, issue);
    }
}
