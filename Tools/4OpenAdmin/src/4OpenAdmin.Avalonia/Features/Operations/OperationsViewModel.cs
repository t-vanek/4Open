using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

public sealed record OperationRow(Guid Id, string Title, string Subtitle, string Status, uint? Member = null)
{
    public bool Highlighted { get; init; }
    public string Caption => HistoryRow.Describe(Status);
    public bool Attention => Status is "Partial" or "Failed" or "Unknown" or "Unverified" or "Degraded" or "ReadinessUnknown" or "ReviewRequired";
}

public sealed partial class OperationsViewModel : PagedViewModel
{
    private static readonly string?[] Actions = [null, "Start", "Stop", "Reconnect", "RestartPolicy", "AutoStart", "Restart", "Recovery", "Maintenance", "AutoRecovery"];
    private static readonly string[] States = ["Accepted", "Applied", "Rejected", "Partial", "Failed", "Unknown"];
    public string[] ActionLabels { get; } = ["Všechny akce", "Spustit", "Zastavit", "Obnovit spojení", "Změnit restart", "AutoStart", "Restartovat", "Nastavení obnovy", "Údržba", "Automatická obnova"];
    public string[] StateLabels { get; } = ["Všechny stavy", "Vyžaduje kontrolu", .. States.Select(HistoryRow.Describe)];
    [ObservableProperty] private string service = "", lookup = "";
    [ObservableProperty] private int actionIndex, stateIndex;
    [ObservableProperty] private OperationRow[] rows = [];
    [ObservableProperty] private HistoryRow? detail;
    [ObservableProperty] private ServiceActionTarget[] members = [];
    [ObservableProperty] private ServiceActionTarget? member;
    [ObservableProperty] private string current = "", link = "";
    [ObservableProperty] private bool canNavigate;
    private ServiceHistoryItem[] _page = [];
    private HistoryRow[] _recent = [];
    private Guid? _selected;
    private uint? _matched;
    private bool _hasPlan;
    internal event Action<ServiceActionReport, MonitoringFrame>? Received;
    internal event Action<Guid, string, string, bool>? Legacy;
    internal event Action<uint>? Navigate;
    [ObservableProperty] private string serviceLabel = "";
    [ObservableProperty] private string repairHint = "";
    private Guid? _highlighted;
    partial void OnServiceChanged(string value)
    {
        ServiceLabel = "";
        FiltersEdited();
    }

    internal void FilterService(ServiceRowViewModel target)
    {
        Service = target.Id.ToString();
        ServiceLabel = $"{target.Name} (#{target.Id})";
    }

    [RelayCommand] private void RemoveService() => Service = "";
    partial void OnStateIndexChanged(int value) => FiltersEdited();
    partial void OnActionIndexChanged(int value) => FiltersEdited();
    partial void OnMemberChanged(ServiceActionTarget? value) => UpdateCurrent();

    protected override void ClearFilters()
    {
        Service = Lookup = "";
        StateIndex = ActionIndex = 0;
        _recent = [];
        Rows = [];
    }

    protected override void ClearRows()
    {
        _highlighted = null;
        _page = [];
        Back();
        Merge();
    }

    internal void UpdateRecent(IEnumerable<HistoryRow> history)
    {
        _recent = history.Where(x => x.ServiceAction).ToArray();
        Merge();
        if (_selected != null) Detail = _recent.FirstOrDefault(x => x.Id == _selected);
    }

    private void Merge()
    {
        var ids = _page.Select(x => x.OperationId).ToHashSet();
        // Keep unresolved local entries separate from the filtered server result.
        var local = _recent.Where(x => !ids.Contains(x.Id) &&
            (!Searchable || x.Pending || x.Status == "Unverified" || x.Id == _selected))
            .Select(x => new OperationRow(x.Id, "Místní evidence   ·   " + x.Detail.Split('\n')[0], "Záznam tohoto účtu", x.DisplayState) { Highlighted = _highlighted == x.Id });
        Rows = [.. local, .. _page.Select(item =>
        {
            var match = item.MatchedServiceId != item.TargetId ? $"   ·   člen {item.MatchedServiceName}" : "";
            var action = Array.IndexOf(Actions, item.Action);
            var label = action > 0 ? ActionLabels[action] : item.Action;
            var recent = _recent.FirstOrDefault(r => r.Id == item.OperationId);
            var state = item.Readiness == ServiceReadiness.Unverified ? "ReadinessUnknown" :
                item.Readiness?.ToString() ?? item.State;
            if (recent != null && (item.Readiness == null || item.Readiness == ServiceReadiness.Pending ||
                recent.Progress?.Verification?.Readiness == item.Readiness) && recent.Status != "Unverified")
                state = recent.DisplayState;
            var reason = item.ReasonCode switch
            {
                null => "", "RestartNotPersisted" => "   ·   Restart neuložen", _ => "   ·   " + Workspace.ReasonText(item.ReasonCode)
            };
            return new OperationRow(item.OperationId, label + (item.TargetId == 0 ? "" : " " + item.TargetName),
                $"{item.AcceptedUtc.ToLocalTime():dd.MM.yyyy HH:mm:ss}{match}{reason}", state, item.MatchedServiceId) { Highlighted = _highlighted == item.OperationId };
        })];
    }

    protected override Task Fetch(DateTimeOffset from, DateTimeOffset until)
    {
        if (Session is not IServiceHistory { SupportsServiceHistory: true } api)
        {
            Notice = "Starší Orchestrator • dostupné jsou místní záznamy a hledání podle ID.";
            return Task.CompletedTask;
        }
        uint? service = null;
        if (!string.IsNullOrWhiteSpace(Service))
        {
            if (!uint.TryParse(Service, out var id))
            {
                Notice = "Zadejte číselné ID služby. Nula označuje AutoStart.";
                return Task.CompletedTask;
            }
            service = id;
        }
        string[]? states = StateIndex switch
        {
            1 => ["Partial", "Failed", "Unknown"], >= 2 => [States[StateIndex - 2]], _ => null
        };
        var query = new ServiceHistoryQuery(Guid.NewGuid(), from, until, service, Actions[Math.Max(0, ActionIndex)],
            states, Continuation: Continuation) { IncludeReadinessIssues = StateIndex == 1 };
        return Read(async (_, token) =>
        {
            var page = await api.ListMyServiceActionsAsync(query, token);
            return () =>
            {
                Back();
                _page = page.Items;
                Continuation = page.Continuation;
                Merge();
                if (_page.Length == 0) Notice = "V tomto období nebyly nalezeny odpovídající zásahy.";
            };
        });
    }

    [RelayCommand]
    private void Back()
    {
        Cancel();
        _selected = null;
        _matched = null;
        _hasPlan = false;
        Detail = null;
        Members = [];
        Member = null;
        Current = Link = RepairHint = "";
        CanNavigate = false;
    }

    internal void Select(Guid id, uint? member = null)
    {
        Back();
        Notice = "";
        _highlighted = _selected = id;
        Merge();
        _matched = member;
        Detail = _recent.FirstOrDefault(r => r.Id == id);
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task Open(OperationRow? row)
    {
        if (row == null) return Task.CompletedTask;
        return Inspect(row.Id, row.Member);
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task Find()
    {
        if (Guid.TryParse(Lookup, out var id) && id != Guid.Empty) return Inspect(id, null);
        Back();
        Notice = "Zadejte platné ID operace.";
        return Task.CompletedTask;
    }

    private Task Inspect(Guid id, uint? member)
    {
        if (Session is not IServiceManagement api) return Task.CompletedTask;
        Select(id, member);
        return Read(async (session, token) =>
        {
            try
            {
                var report = await api.GetServiceActionReportAsync(id, token);
                return () => Received?.Invoke(report, session.ReadMonitoring());
            }
            catch (ControlException ex) when (ex.Code == "InvalidPlan" && !token.IsCancellationRequested)
            {
                return () => Legacy?.Invoke(id, "Rejected", Workspace.ReasonText(ex.Code), false);
            }
            catch (ControlException ex) when (ex.Code == "NotFound" && !token.IsCancellationRequested)
            {
                var old = await api.GetOperationAsync(id, token);
                return () => Legacy?.Invoke(id, old.State, "Starší záznam bez plánu. " + old.ReasonCode, false);
            }
        });
    }

    internal void ShowTargets(HistoryRow row)
    {
        if (_selected != row.Id || row.Targets == null) return;
        _hasPlan = true;
        var id = Member?.ServiceId ?? _matched ?? row.TargetId;
        if (row.TargetId != 0 && !Members.SequenceEqual(row.Targets))
            Members = row.Targets;
        Member = Members.FirstOrDefault(x => x.ServiceId == id);
        UpdateCurrent();
    }

    internal void UpdateCurrent()
    {
        RepairHint = "";
        CanNavigate = false;
        if (Session == null || Detail == null || !_hasPlan) return;
        var frame = Session.ReadMonitoring();
        var time = $"Snímek {frame.CapturedAt.ToLocalTime():dd.MM. HH:mm:ss}";
        if (frame.Source != MonitoringSource.Live) { Current = time + "   ·   data nejsou aktuální"; return; }
        if (Member == null && Members.Length > 0) { Current = time + "   ·   vyberte službu"; return; }
        if (Member == null) { Current = time + $"   ·   AutoStart {(frame.AutoStart.Enabled ? "zapnut" : "vypnut")}"; return; }
        if (!frame.Services.TryGetValue(Member.ServiceId, out var service))
        {
            Current = time + "   ·   služba není v aktuálním přehledu";
            return;
        }
        var state = ServiceHealthEvaluator.Evaluate(frame, service).Process switch
        {
            ServiceStatus.Running => "běží",
            ServiceStatus.Stopped => "zastavena",
            _ => "stav procesu neověřen"
        };
        if (ServiceBinding.Resolve(service).Supports("RestartPolicy") && service.RestartEnabled.HasValue && service.RestartPersisted == false &&
            Session is IServiceManagement { SupportsServicePlans: true } management && management.AllowsServiceGroup(service.GroupId) &&
            Session.Permissions.Contains("services.read") &&
            Session.Permissions.Contains("services.restart-policy.write") && Session.Permissions.Contains("operations.read.own"))
            RepairHint = "Nastavení není uložené. V detailu služby zvolte Opravit uložení restartu.";
        var restart = service.RestartEnabled switch { true => "povolen", false => "zakázán", _ => "neznámý" };
        Current = $"{time}\n{service.Name}   ·   {state}   ·   restart {restart}" +
            (service.RestartPersisted switch { false => "   ·   neuloženo", true => "   ·   uloženo", _ => "   ·   uložení neověřeno" });
        Link = $"Zobrazit {service.Name}";
        CanNavigate = true;
    }

    [RelayCommand]
    private void ShowService()
    {
        if (CanNavigate && Member != null) Navigate?.Invoke(Member.ServiceId);
    }
}
