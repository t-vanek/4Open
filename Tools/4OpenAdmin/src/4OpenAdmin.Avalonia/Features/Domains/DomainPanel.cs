using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;
using Microsoft.AspNetCore.SignalR;

namespace FourOpen.Admin.Desktop;

internal sealed record RealmSummary(string? Name, DateTimeOffset At, int? Channels, long? Capacity);

internal sealed class DomainPanel
{
    internal MonitoringFrame? Frame { get; private set; }
    internal bool Live => Frame?.Source == MonitoringSource.Live;
    internal string Name { get; private set; } = "";
    internal InstanceOverview? Instance { get; private set; }
    internal InfrastructureOverview? Infrastructure { get; private set; }
    internal InfrastructureSample? Sample => Live && CanMeasure ? Infrastructure?.Current(Frame!.ServerNow) : null;
    internal InstancePopulation Population { get; private set; } = new(new Dictionary<byte, uint?>(), null);
    internal ServiceRowViewModel[] Rows { get; private set; } = [];
    internal IEnumerable<ServiceRowViewModel> Shared => Rows.Where(r => r.GroupId == 0);
    internal bool CanMeasure { get; private set; }
    internal string? Error { get; private set; }
    internal List<PlayerPoint> Points { get; } = [];
    internal List<InfrastructureSample> History { get; } = [];
    internal event Action? Changed;
    internal void Refresh() => Changed?.Invoke();

    private DateTimeOffset _inventoryAt, _metricsAt;
    private bool _inventoryPending, _metricsPending;
    private SessionContext _context;
    private CancellationTokenSource? _scope;
    private byte[] _groups = [];
    private bool _agentAccess;

    internal void Reset()
    {
        var old = _scope;
        _scope = null;
        old?.Cancel();
        old?.Dispose();
        _groups = [];
        _inventoryPending = _metricsPending = false;
        _inventoryAt = _metricsAt = default;
        Instance = null;
        Infrastructure = null;
        Error = null;
        History.Clear();
        Points.Clear();
        Population = new(new Dictionary<byte, uint?>(), null);
        Frame = null;
        Rows = [];
        Name = "";
        CanMeasure = false;
    }

    internal void Update(IDesktopAdminSession session, MonitoringFrame frame, Workspace workspace)
    {
        var groups = workspace.Realms.Groups;
        var context = SessionContext.From(frame);
        var global = RealmPanel.CanRead(session, 0);
        var agents = global && session.Permissions.Contains("agents.read");
        var canMeasure = agents && session is IInfrastructureReader { SupportsInfrastructure: true };
        if (_scope == null || _context != context || !_groups.SequenceEqual(groups) || _agentAccess != agents || CanMeasure != canMeasure)
        {
            Reset();
            _context = context;
            _groups = groups;
            _agentAccess = agents;
            _scope = new();
        }
        Frame = frame;
        Rows = workspace.Services.AllServices.Where(r => RealmPanel.CanRead(session, r.GroupId)).ToArray();
        Population = InstancePopulation.Read(frame, groups);
        var now = frame.ServerNow;
        if (Population.Total is uint total && (Points.Count == 0 || now - Points[^1].Time >= TimeSpan.FromMinutes(1)))
        {
            Points.Add(new(now, total));
            Points.RemoveAll(p => now - p.Time > TimeSpan.FromDays(7));
        }

        CanMeasure = canMeasure;
        if (workspace.Page == 7 && Live && workspace.Route.Area != DomainArea.Realm)
        {
            var token = _scope.Token;
            if (agents && session is IInstanceReader { SupportsInstance: true } reader &&
                !_inventoryPending && now >= _inventoryAt)
            {
                _inventoryAt = now.AddSeconds(15);
                _inventoryPending = true;
                _ = Load(async () => { var value = await reader.GetInstanceOverviewAsync(token); return () => Instance = value; },
                    () => _inventoryPending = false, () => Instance = null);
            }
            if (CanMeasure && !_metricsPending && now >= _metricsAt)
            {
                _metricsAt = now.AddSeconds(2);
                _metricsPending = true;
                _ = Load(async () =>
                {
                    var value = await ((IInfrastructureReader)session).GetInfrastructureAsync(token);
                    return () =>
                    {
                        Infrastructure = value;
                        Error = null;
                        if (Sample is { } sample && (History.Count == 0 || sample.MeasuredAtUtc > History[^1].MeasuredAtUtc))
                        {
                            History.Add(sample);
                            History.RemoveAll(p => sample.MeasuredAtUtc - p.MeasuredAtUtc > TimeSpan.FromMinutes(10));
                        }
                    };
                }, () => _metricsPending = false, () =>
                {
                    Infrastructure = null;
                    Error = "Měření se nepodařilo načíst. Další pokus proběhne automaticky.";
                });
            }

            async Task Load(Func<Task<Action>> read, Action finished, Action unavailable)
            {
                bool Valid() => !token.IsCancellationRequested && context.IsCurrent(session) &&
                    session.Permissions.Contains("services.read") &&
                    (!agents || session.Permissions.Contains("agents.read") && RealmPanel.CanRead(session, 0));
                try
                {
                    var apply = await read();
                    if (Valid()) apply();
                }
                catch (Exception ex) when (ex is ControlException or OperationCanceledException or IOException
                    or InvalidOperationException or InvalidDataException or HubException
                    or System.Net.WebSockets.WebSocketException or TimeoutException)
                {
                    if (Valid()) unavailable();
                }
                finally { if (!token.IsCancellationRequested) finished(); }
            }
        }
        Name = Instance?.Instance.Name ?? (session as AdminSessionV2)?.SelectedAgent?.Name ??
            (agents ? frame.Agent?.NodeName : null) ?? workspace.EnvironmentLabel;
        Refresh();
    }
}
