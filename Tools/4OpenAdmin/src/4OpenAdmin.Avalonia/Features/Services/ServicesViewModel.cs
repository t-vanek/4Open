using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FourOpen.Admin.Client;

namespace FourOpen.Admin.Desktop;

public sealed partial class ServicesViewModel : ObservableObject
{
    private readonly Dictionary<uint, ServiceRowViewModel> _byId = [];
    internal IReadOnlyList<ServiceRowViewModel> AllServices => _all;
    private ServiceRowViewModel[] _all = [];
    private MonitoringFrame? _frame;
    public ObservableCollection<ServiceRowViewModel> Rows { get; } = [];
    public bool ShowingList => Selected == null;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ListSelection)), NotifyPropertyChangedFor(nameof(ShowingList))] private ServiceRowViewModel? selected;
    private ServiceRowViewModel? _returnSelection;
    internal bool Inspecting { get; private set; }

    // Open a temporary detail without clearing filters, changing the row order or scrolling the list.
    public ServiceRowViewModel? ListSelection
    {
        get => Inspecting ? null : Selected;
        set
        {
            if (Inspecting && value == null) return;
            Inspecting = false;
            _returnSelection = null;
            Selected = value;
        }
    }

    internal bool Inspect(uint id, Guid epoch)
    {
        if (_frame?.Cursor.ServerEpoch != epoch || !_byId.TryGetValue(id, out var row)) return false;
        if (!Inspecting) _returnSelection = Selected;
        Inspecting = true;
        Selected = row;
        OnPropertyChanged(nameof(ListSelection));
        return true;
    }
    [ObservableProperty] private ServiceDetailViewModel? detail;
    [ObservableProperty] private string sourceLabel = "", summary = "", message = "", attention = "";
    [ObservableProperty] private string allLabel = "", problemLabel = "", unverifiedLabel = "", countLabel = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StatusHeader))] private bool live;
    [ObservableProperty] private bool empty, hasFilters;
    [ObservableProperty] private string query = "";
    [ObservableProperty] private bool onlyProblems, onlyUnverified;
    public bool ShowingAll => !OnlyProblems && !OnlyUnverified && !OnlyRunning && !OnlyOutages;
    [ObservableProperty] private string[] groups = [AllGroups], types = [AllTypes];
    private const string AllGroups = "Všechny skupiny", AllTypes = "Všechny typy", AllStates = "Všechny stavy";
    [ObservableProperty] private string? group = AllGroups, type = AllTypes, state = AllStates;
    public string[] States { get; } = [AllStates, "V provozu", "Výpadek", "Vyžaduje zásah", "Omezený provoz",
        "Spouštění", "Zastavování", "Obnovování", "Zastaveno", "Pozastaveno", "Neověřeno", "Bez odezvy", "Odpojeno", "Údržba"];

    private void ChangeFilter()
    {
        if (Topology && Inspecting) CloseDetail();
        Filter();
    }

    partial void OnQueryChanged(string value) => ChangeFilter();
    partial void OnGroupChanged(string? value) => ChangeFilter();
    partial void OnTypeChanged(string? value) => ChangeFilter();
    partial void OnStateChanged(string? value) => ChangeFilter();
    partial void OnOnlyProblemsChanged(bool value)
    {
        if (value) OnlyRunning = OnlyOutages = OnlyUnverified = false;
        OnPropertyChanged(nameof(ShowingAll));
        Filter();
    }

    partial void OnOnlyUnverifiedChanged(bool value)
    {
        if (value) OnlyRunning = OnlyOutages = OnlyProblems = false;
        OnPropertyChanged(nameof(ShowingAll));
        Filter();
    }
    partial void OnSelectedChanged(ServiceRowViewModel? value) => UpdateDetail();

    [RelayCommand] private void ShowAll()
    {
        OnlyRunning = OnlyOutages = OnlyProblems = OnlyUnverified = false;
        if (State is "Odpojeno" or "Bez odezvy") State = AllStates;
    }
    [RelayCommand] private void ShowUnverified() => OnlyUnverified = true;
    [RelayCommand]
    private void CloseDetail()
    {
        Inspecting = false;
        Selected = _returnSelection != null && Rows.Contains(_returnSelection) ? _returnSelection : null;
        _returnSelection = null;
        OnPropertyChanged(nameof(ListSelection));
    }
    [RelayCommand] private void ShowProblems() => OnlyProblems = true;
    [RelayCommand] private void Reset()
    {
        Query = "";
        Group = AllGroups;
        Type = AllTypes;
        State = AllStates;
        ShowAll();
    }

    internal void Clear()
    {
        NeedsAttentionOnly = false;
        Inspecting = false;
        _returnSelection = null;
        _frame = null;
        Topology = false;
        DetailTab = "overview";
        PeriodIndex = 0;
        NeedsAttentionOnly = false;
        PolicySummary = OfflineLabel = TimeoutLabel = "";
        UpdateDiagnostics();
        _byId.Clear();
        _all = [];
        MatchRestart(null);
        RefreshPriority();
        Live = false;
        Summarize();
        Selected = null;
        Rows.Clear();
        Order = new();
        Grouping = NoGrouping;
        Reset();
        Groups = [AllGroups];
        Types = [AllTypes];
        Summary = Message = Attention = SourceLabel = "";
    }

    internal void Update(MonitoringFrame frame, IReadOnlyList<string>? permissions = null, IServiceManagement? management = null, Func<byte, bool>? visible = null)
    {
        var epochChanged = _frame?.Cursor.ServerEpoch != frame.Cursor.ServerEpoch;
        if (Selected is { } current && (epochChanged || !current.Target.Matches(frame) ||
            visible?.Invoke(current.GroupId) == false)) LeaveDetail();
        if (epochChanged) _byId.Clear();
        _frame = frame;
        Live = frame.Source == MonitoringSource.Live;
        SourceLabel = frame.Source switch
        {
            MonitoringSource.Live => "Připojeno",
            MonitoringSource.Offline => "Spojení přerušeno",
            MonitoringSource.Delayed => "Opožděná data",
            _ => "Synchronizace"
        };
        var age = ServiceRowViewModel.Age(frame.ServerNow - frame.CapturedAt);
        Message = frame.Source switch
        {
            MonitoringSource.Live => $"Orchestrator   ·   Snímek {age}",
            MonitoringSource.Offline => $"Spojení s Orchestratorem přerušeno. Připojuji se znovu na pozadí. Poslední snímek {age}",
            MonitoringSource.Delayed when frame.LastCycle is { } cycle &&
                frame.ServerNow - cycle >= TimeSpan.FromSeconds(5) => "Orchestrator   ·   Monitorovací cyklus je opožděný",
            MonitoringSource.Delayed => $"Orchestrator   ·   Opožděná data   ·   Snímek {age}",
            _ => "Orchestrator   ·   Ověřuji aktuálnost dat…"
        };
        Summary = !Live ? "Čekáme na obnovení monitoringu" :
            frame.Host is { } host ? $"Orchestrator {host.Version}  ·  spuštěn {host.StartedAtUtc.ToLocalTime():d. M. HH:mm}" :
            "Provoz a správa herních serverů";

        foreach (var removed in _byId.Keys.Where(id => !frame.Services.TryGetValue(id, out var item) || visible?.Invoke(item.GroupId) == false).ToArray())
            _byId.Remove(removed);
        foreach (var service in frame.Services.Values)
        {
            if (visible?.Invoke(service.GroupId) == false) continue;
            if (!_byId.TryGetValue(service.Id, out var row) || row.Target != ServiceTarget.From(service))
                _byId[service.Id] = row = new(service.Id);
            row.Topology = Topology;
            row.Update(frame, service, management?.AllowsServiceGroup(service.GroupId) == false ? [] : permissions);
        }
        _all = _byId.Values.OrderBy(r => frame.Services[r.Id].GroupId).ThenBy(r => r.Id).ToArray();
        var groups = _all.Select(r => r.Group).Distinct().Prepend(AllGroups).ToArray();
        var types = _all.Select(r => r.Type).Distinct().Order().Prepend(AllTypes).ToArray();
        if (!groups.SequenceEqual(Groups))
        {
            var previous = Group;
            Groups = groups;
            Group = groups.Contains(previous) ? previous : AllGroups;
        }
        if (!types.SequenceEqual(Types))
        {
            var previous = Type;
            Types = types;
            Type = types.Contains(previous) ? previous : AllTypes;
        }
        RefreshPriority();
        Summarize();
        OfflineLabel = $"Odpojeno  {_all.Count(r => r.Disconnected)}";
        TimeoutLabel = $"Bez odezvy  {_all.Count(r => r.Health.Response == ServiceResponse.Timeout)}";
        PolicySummary = !Live ? "Čekáme na aktuální snímek." :
            !frame.HasObservation ? "Vyhodnocení chybí. Ověřte verzi Orchestratoru." :
            frame.MissingPolicySources.Length > 0 ? $"V pravidlech chybí služby  #{string.Join(", #", frame.MissingPolicySources)}" :
            $"Návrhy nemění běh služeb";
        int problems = _all.Count(r => r.HasIssue);
        Attention = !Live ? "Stav nelze ověřit" : problems != 0 ? $"Ke kontrole   {problems}" :
            _all.Any(r => !r.Good) ? "Neúplné ověření" : _all.Length == 0 ? "" : "Vše v pořádku";
        Filter();
        UpdateDetail();
    }

    private void UpdateDetail()
    {
        UpdateNavigator();
        Detail = Selected != null && _frame != null ? ServiceDetailViewModel.From(Selected, _frame) : null;
        UpdateDiagnostics();
        RefreshGraph();
    }

    private void Filter()
    {
        var query = Query.Trim();
        bool Contains(string text) => text.Contains(query, StringComparison.OrdinalIgnoreCase);
        bool Matches(ServiceRowViewModel r) =>
            (Group is null or AllGroups || r.Group == Group) && (Type is null or AllTypes || r.Type == Type) &&
            (State is null or AllStates || (State is "Odpojeno" or "Bez odezvy" ? r.LastLiveStatus == State : r.LastLiveLabel == State)) &&
            (query.Length == 0 || Contains(r.Name) || Contains(r.Group) || Contains(r.Type) || Contains(r.Machine) ||
                Contains(r.LastLiveLabel) || Contains(r.Id.ToString()) || Contains(r.LastLiveProblems) ||
                Contains(r.Process) || Contains(r.Link) || Contains(r.LastLiveStatus));
        HasFilters = OnlyRunning || OnlyOutages || OnlyProblems || OnlyUnverified || query.Length != 0 || Group is not (null or AllGroups) ||
            Type is not (null or AllTypes) || State is not (null or AllStates);
        var matches = _all.Where(Matches).ToArray();
        AllLabel = $"Všechny  {matches.Length}";
        bool AttentionNeeded(ServiceRowViewModel r) => r.LastLiveIssue != null;
        ProblemLabel = $"Ke kontrole  {matches.Count(AttentionNeeded)}";
        UnverifiedLabel = $"Neověřené  {matches.Count(r => r.Unverified)}";
        var visible = Arrange(OnlyRunning ? matches.Where(r => r.LastLiveCondition == ServiceCondition.Running).ToArray() :
            OnlyOutages ? matches.Where(r => r.LastLiveCondition == ServiceCondition.Outage).ToArray() :
            OnlyProblems ? matches.Where(AttentionNeeded).ToArray() :
            OnlyUnverified ? matches.Where(r => r.Unverified).ToArray() : matches);
        CountLabel = (Live ? "Zobrazeno" : "Poslední výběr") + $" {visible.Length} z {_all.Length} služeb" +
            (Grouping is null or NoGrouping ? "" : $"    ·    {Grouping}");
        // Keep the list, realized containers, scroll offset and selection across telemetry ticks.
        var selection = Selected;
        var wanted = visible.ToHashSet();
        for (var i = Rows.Count - 1; i >= 0; --i)
            if (!wanted.Contains(Rows[i])) Rows.RemoveAt(i);
        for (var i = 0; i < visible.Length; ++i)
        {
            if (i < Rows.Count && Rows[i] == visible[i]) continue;
            var old = Rows.IndexOf(visible[i]);
            // Avalonia temporarily clears SelectedItem when that item itself moves.
            // Move its neighbours instead so a pending service plan keeps its target.
            if (old >= 0 && visible[i] == selection)
            {
                for (int j = old; j > i; --j) Rows.Move(j - 1, j);
            }
            else if (old >= 0) Rows.Move(old, i);
            else Rows.Insert(i, visible[i]);
        }
        if (!Inspecting) Selected = selection != null && wanted.Contains(selection) ? selection : null;
        Empty = Rows.Count == 0;
        RefreshGraph();
    }
}
