using System.Threading.Channels;
using Microsoft.Extensions.Options;
using FourOpen.Orchestrator.Core;
using FourOpen.Orchestrator.Core.Control;

namespace FourOpen.Orchestrator.Host;

// Single writer. Only detached contracts leave the control mailbox.
// Capture never waits on the control database, a client or the publisher.
public sealed class Projection(ControlMailbox mailbox, IOptions<ControlServerOptions> options, ILogger<Projection> log,
    ServicePolicyEvaluator policies, DockerControl? docker = null, AgentSessions? agents = null)
    : BackgroundService, ISettingsSink
{
    private readonly ControlHostStatus _host = new(
        typeof(Projection).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion.Split('+')[0] ?? "",
        DateTimeOffset.UtcNow);
    private readonly Guid _epoch = Guid.NewGuid();
    public Guid ServerEpoch => _epoch;
    public AutoStartSetting? Setting => _setting;
    private long _samples;
    private long _interruptions;
    private readonly Channel<SnapshotBatch> _feed = Channel.CreateBounded<SnapshotBatch>(
        new BoundedChannelOptions(1) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest },
        _ => ControlTelemetry.Coalesced.Add(1));
    internal ChannelReader<SnapshotBatch> Feed => _feed.Reader;
    private volatile Snapshot? _current;
    private volatile AutoStartSetting? _setting;
    private readonly Lock _settingsLock = new();
    public Snapshot? Current => _current;
    public DateTimeOffset LastCycle => _current?.Latest.LastMonitorCycleUtc ?? default;

    public void Committed(AutoStartSetting setting)
    {
        lock (_settingsLock)
        {
            if (_setting != null && _setting.SettingsRevision >= setting.SettingsRevision) return;
            mailbox.AutoStart = setting.Enabled;
            _setting = setting;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await mailbox.WaitForStartupAsync(stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        do
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                using var refresh = new ControlTelemetry.Timer("projection.capture");
                await Collect(timeout.Token);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                ControlTelemetry.Failure(ex);
                _interruptions++;
                ControlTelemetry.RefreshErrors.Add(1);
                log.LogWarning("Control refresh delayed ({Reason}).", ex.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task Collect(CancellationToken token)
    {
        if (_setting == null) return; // initialized by ControlHost.Prepare before accepting traffic
        var (snapshot, processes) = await mailbox.ExecuteAsync(service =>
        {
            long tick = Environment.TickCount64;
            return (Capture(service, _setting!), service.State.Services.Values.Where(x => x.Process != null)
                .ToDictionary(x => x.Id, x => new ProcessObservation(service.ProcessBusy(x), tick < x.RestartAfterTick)));
        }, token);
        var batch = SnapshotBatch.Compare(_current, snapshot, _interruptions);
        var observation = policies.Evaluate(batch.State, processes);
        var current = batch.State with { Latest = batch.State.Latest with { Observation = observation } };
        _current = current;
        _feed.Writer.TryWrite(batch with { State = current });
    }

    private Snapshot Capture(ControlService service, AutoStartSetting setting)
    {
        static DateTimeOffset? Time(long time) => time == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(time);
        var state = service.State;
        var agent = agents?.Read();
        var services = state.Services.Values.Select(s => Project(s, docker?.Read(s))).ToArray();
        Service Project(ServiceInstance s, DockerControl.Observation? container) => new(s.Id, s.Group.GroupId, s.SvrType.Type,
            s.ServerId, s.Machine.MachineId, s.Name, container?.Status ?? s.Status, s.Conn == null ? "Disconnected" : "Connected")
        {
            RestartEnabled = s.Process == null ? null : s.ManagerControl,
            RestartPersisted = s.Process == null ? null : s.RestartPersisted,
            AgentObserved = s.ObservationOnly,
            Binding = ServiceBindings.For(s, container, agent?.NodeId),
            ControlMode = container != null ? "Docker" : s.Process == null ? "MonitorOnly" : "Managed",
            LinkGeneration = s.LinkGeneration,
            ConnectedAtUtc = s.ConnectedAtUtc,
            HostLabel = s.ObservationOnly ? agents?.NodeName : s.Machine.Name,
            Activity = ServiceActivities.For(s),
            LocalMetrics = s.Process != null && s.Machine.MachineId == options.Value.LocalMachineId
        };
        var samples = state.Services.Values.Where(s => s.ReceivedAt.HasValue).Select(s => new ServiceSample(
            s.Id, s.ReceivedAt!.Value, s.Sessions, s.Users, s.ActiveUser, s.MaxUser, Time(s.PickTime),
            s.PingMs, s.StopCount, Time(s.LatestStop))
        {
            LinkGeneration = s.SampleGeneration,
            Log = s.LogStatistics is { } stats ? new(stats.Accepted, stats.Rejected) : null,
            RegisteredMaps = s.RegisteredMaps?.Select(pair =>
                new WorldMapRegistration(pair.Key, pair.Value.Players, pair.Value.Generation)
                    { Channels = pair.Value.Channels?.ToArray() }).ToArray()
        }).ToArray();
        MachineSample[] machines = service.LastPlatform is { } p ?
            [new(options.Value.LocalMachineId, service.LastMonitorCycle, p.Cpu, p.Mem, p.Net)] : [];
        return new(new(_epoch, 0), setting,
            state.Groups.Values.Select(g => new NamedItem(g.GroupId, g.Name)).ToArray(),
            state.Machines.Values.Select(m => new NamedItem(m.MachineId, m.Name)).ToArray(),
            state.SvrTypes.Values.Select(t => new NamedItem(t.Type, t.Name)).ToArray(),
            services, new(_epoch, ++_samples, samples, machines)
            {
                Host = _host,
                Agent = agent,
                AgentServices = agents?.RoutedObservations(),
                CapturedAtUtc = DateTimeOffset.UtcNow,
                LastMonitorCycleUtc = service.LastMonitorCycle
            });
    }
}
