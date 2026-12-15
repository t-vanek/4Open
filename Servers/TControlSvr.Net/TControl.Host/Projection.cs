using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TControl.Server;
using TControl.Server.Control;

namespace TControl.Host;

public sealed class Projection(ControlMailbox mailbox, IOptions<ControlServerOptions> options, Sessions sessions,
    IDbContextFactory<ControlDb> factory, IHubContext<ControlHub, IAdminEventsV2> hub, ILogger<Projection> log,
    ServicePolicyEvaluator policies, DockerControl? docker = null)
    : BackgroundService, ISettingsSink
{
    private readonly Guid _epoch = Guid.NewGuid();
    public Guid ServerEpoch => _epoch;
    public AutoStartSetting? Setting => _setting;
    private long _sequence;
    private long _samples;
    private bool _reset;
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
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        do
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                await Refresh(timeout.Token);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _reset = true;
                ControlTelemetry.RefreshErrors.Add(1);
                log.LogWarning("Control refresh delayed ({Reason}).", ex.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task Refresh(CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        // Also reconcile an ambiguous commit (e.g. the caller disconnected while SQL committed).
        Committed((await db.Settings.AsNoTracking().SingleAsync(s => s.Id == 1, token)).Value());
        var (snapshot, processes) = await mailbox.ExecuteAsync(service =>
        {
            long tick = Environment.TickCount64;
            return (Capture(service, _setting!), service.State.Services.Values.Where(x => x.Process != null)
                .ToDictionary(x => x.Id, x => new ProcessObservation(service.ProcessBusy(x), tick < x.RestartAfterTick)));
        }, token);
        var previous = _current;
        var changes = new List<ServiceChange>();
        var old = previous?.Services.ToDictionary(s => s.Id);
        // V2 has no deletion event. Advance the cursor so an earlier in-flight snapshot cannot restore a removed ID.
        bool topologyChanged = previous != null &&
            (previous.Services.Select(s => s.Id).Except(snapshot.Services.Select(s => s.Id)).Any() ||
             !previous.Machines.SequenceEqual(snapshot.Machines) || !previous.Groups.SequenceEqual(snapshot.Groups) ||
             !previous.ServiceTypes.SequenceEqual(snapshot.ServiceTypes));
        if (topologyChanged) ++_sequence;
        else if (old != null)
            foreach (var service in snapshot.Services)
                if (old.GetValueOrDefault(service.Id) != service)
                    changes.Add(new(new(_epoch, ++_sequence), service));

        AutoStartChange? auto = null;
        if (previous != null && previous.AutoStart != snapshot.AutoStart)
            auto = new(new(_epoch, ++_sequence), snapshot.AutoStart);
        snapshot = snapshot with { Cursor = new(_epoch, _sequence) };
        snapshot = snapshot with { Latest = snapshot.Latest with { Observation = policies.Evaluate(snapshot, processes) } };
        _current = snapshot;
        var enabled = await db.Operators.Where(a => a.Enabled).Select(a => new Operator(a.Id, a.Role, a.Stamp)).ToListAsync(token);
        var clients = hub.Clients.Clients(sessions.Recipients(enabled.ToHashSet(), out var ended));
        foreach (var (connection, session) in ended)
            await hub.Clients.Client(connection).SessionEnded(new(session, "AccessRevoked")).WaitAsync(token);
        if (_reset || topologyChanged)
        {
            await clients.SnapshotRequired(new(_epoch, _reset ? "RefreshInterrupted" : "TopologyChanged")).WaitAsync(token);
            _reset = false;
        }
        foreach (var change in changes) await clients.ServiceChanged(change).WaitAsync(token);
        if (auto != null) await clients.AutoStartChanged(auto).WaitAsync(token);
        await clients.TelemetryReceived(snapshot.Latest).WaitAsync(token);

        // A restart creates a new epoch. An outstanding transaction is covered by the fresh snapshot.
        var pending = await db.Outbox.Where(n => n.Revision <= snapshot.AutoStart.SettingsRevision).ToListAsync(token);
        if (pending.Count == 0) return;
        if (auto == null) await clients.SnapshotRequired(new(_epoch, "PendingCommit")).WaitAsync(token);
        db.Outbox.RemoveRange(pending);
        await db.SaveChangesAsync(token);
    }

    private Snapshot Capture(ControlService service, AutoStartSetting setting)
    {
        static DateTimeOffset? Time(long time) => time == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(time);
        var state = service.State;
        var services = state.Services.Values.Select(s => Project(s, docker?.Read(s))).ToArray();
        Service Project(ServiceInstance s, DockerControl.Observation? container) => new(s.Id, s.Group.GroupId, s.SvrType.Type,
            s.ServerId, s.Machine.MachineId, s.Name, container?.Status ?? s.Status, s.Conn == null ? "Disconnected" : "Connected")
        {
            RestartEnabled = s.Process == null ? null : s.ManagerControl,
            RestartPersisted = s.Process == null ? null : s.RestartPersisted,
            ControlMode = container != null ? "Docker" : s.Process == null ? "MonitorOnly" : "Managed",
            LinkGeneration = s.LinkGeneration,
            ConnectedAtUtc = s.ConnectedAtUtc,
            HostLabel = s.Machine.Name,
            LocalMetrics = s.Process != null && s.Machine.MachineId == options.Value.LocalMachineId
        };
        var samples = state.Services.Values.Where(s => s.ReceivedAt.HasValue).Select(s => new ServiceSample(
            s.Id, s.ReceivedAt!.Value, s.Sessions, s.Users, s.ActiveUser, s.MaxUser, Time(s.PickTime),
            s.PingMs, s.StopCount, Time(s.LatestStop)) { LinkGeneration = s.SampleGeneration }).ToArray();
        MachineSample[] machines = service.LastPlatform is { } p ?
            [new(options.Value.LocalMachineId, service.LastMonitorCycle, p.Cpu, p.Mem, p.Net)] : [];
        return new(new(_epoch, 0), setting,
            state.Groups.Values.Select(g => new NamedItem(g.GroupId, g.Name)).ToArray(),
            state.Machines.Values.Select(m => new NamedItem(m.MachineId, m.Name)).ToArray(),
            state.SvrTypes.Values.Select(t => new NamedItem(t.Type, t.Name)).ToArray(),
            services, new(_epoch, ++_samples, samples, machines)
            {
                CapturedAtUtc = DateTimeOffset.UtcNow,
                LastMonitorCycleUtc = service.LastMonitorCycle
            });
    }
}
