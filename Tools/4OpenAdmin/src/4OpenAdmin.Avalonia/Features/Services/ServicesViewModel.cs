using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FourOpen.Admin.Client;

namespace FourOpen.Admin.Desktop;

public sealed partial class ServicesViewModel : ObservableObject
{
    private readonly Dictionary<uint, ServiceRowViewModel> _byId = [];
    private ServiceRowViewModel[] _all = [];
    private MonitoringFrame? _frame;
    public ObservableCollection<ServiceRowViewModel> Rows { get; } = [];
    [ObservableProperty] private ServiceRowViewModel? selected;
    [ObservableProperty] private ServiceDetailViewModel? detail;
    [ObservableProperty] private string sourceLabel = "", summary = "", message = "", attention = "";
    [ObservableProperty] private string allLabel = "", problemLabel = "", statusHeader = "";
    [ObservableProperty] private bool live, empty, hasFilters;
    [ObservableProperty] private string query = "";
    [ObservableProperty] private bool onlyProblems;
    [ObservableProperty] private string[] groups = [AllGroups], types = [AllTypes];
    private const string AllGroups = "Všechny skupiny", AllTypes = "Všechny typy", AllStates = "Všechny stavy";
    [ObservableProperty] private string? group = AllGroups, type = AllTypes, state = AllStates;
    public string[] States { get; } = [AllStates, "V pořádku", "Bez odezvy", "Čekání", "Bez dat",
        "Připojeno", "Odpojeno", "Neověřeno", "Běží", "Zastaveno", "Spouští se", "Zastavuje se",
        "Pozastaveno", "Pozastavuje se", "Obnovuje se"];

    partial void OnQueryChanged(string value) => Filter();
    partial void OnGroupChanged(string? value) => Filter();
    partial void OnTypeChanged(string? value) => Filter();
    partial void OnStateChanged(string? value) => Filter();
    partial void OnOnlyProblemsChanged(bool value) => Filter();
    partial void OnSelectedChanged(ServiceRowViewModel? value) => UpdateDetail();

    [RelayCommand] private void ShowAll() => OnlyProblems = false;
    [RelayCommand] private void ShowProblems() => OnlyProblems = true;
    [RelayCommand] private void Reset()
    {
        Query = "";
        Group = AllGroups;
        Type = AllTypes;
        State = AllStates;
        OnlyProblems = false;
    }

    internal void Clear()
    {
        _frame = null;
        _byId.Clear();
        _all = [];
        Selected = null;
        Rows.Clear();
        Reset();
        Groups = [AllGroups];
        Types = [AllTypes];
        Summary = Message = Attention = SourceLabel = "";
        Live = false;
    }

    internal void Update(MonitoringFrame frame)
    {
        uint? reselect = null;
        if (_frame?.Cursor.ServerEpoch != frame.Cursor.ServerEpoch)
        {
            reselect = Selected?.Id;
            _byId.Clear();
        }
        _frame = frame;
        Live = frame.Source == MonitoringSource.Live;
        SourceLabel = frame.Source switch
        {
            MonitoringSource.Live => "Připojeno",
            MonitoringSource.Offline => "Spojení přerušeno",
            MonitoringSource.Delayed => "Opožděná data",
            _ => "Synchronizace"
        };
        StatusHeader = Live ? "Monitoring" : "Poslední stav";
        var age = ServiceRowViewModel.Age(frame.ServerNow - frame.CapturedAt);
        Message = frame.Source switch
        {
            MonitoringSource.Live => $"TControl   ·   Snímek {age}",
            MonitoringSource.Offline => $"Spojení s TControlem přerušeno   ·   Snímek {age}",
            MonitoringSource.Delayed when frame.LastCycle is { } cycle &&
                frame.ServerNow - cycle >= TimeSpan.FromSeconds(5) => "TControl   ·   Monitorovací cyklus je opožděný",
            MonitoringSource.Delayed => $"TControl   ·   Opožděná data   ·   Snímek {age}",
            _ => "TControl   ·   Ověřuji aktuálnost dat…"
        };
        Summary = Live ? $"Služby  {frame.Services.Count}    /    Skupiny  {frame.Groups.Count}    /    AutoStart {(frame.AutoStart.Enabled ? "zapnut" : "vypnut")}" :
            $"Poslední známý stav   ·   {ServiceRowViewModel.Time(frame.CapturedAt, frame.ServerNow)}";

        foreach (var removed in _byId.Keys.Where(id => !frame.Services.ContainsKey(id)).ToArray())
            _byId.Remove(removed);
        foreach (var service in frame.Services.Values)
        {
            if (!_byId.TryGetValue(service.Id, out var row))
                _byId.Add(service.Id, row = new(service.Id));
            row.Update(frame, service);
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
        int problems = _all.Count(r => r.Problem);
        Attention = !Live ? "Stav nelze ověřit" : problems != 0 ? $"Ke kontrole   {problems}" :
            _all.Any(r => !r.Good) ? "Neúplné ověření" : _all.Length == 0 ? "" : "Vše v pořádku";
        Filter();
        if (reselect.HasValue) Selected = Rows.FirstOrDefault(r => r.Id == reselect.Value);
        UpdateDetail();
    }

    private void UpdateDetail() => Detail = Selected != null && _frame != null
        ? ServiceDetailViewModel.From(Selected, _frame) : null;

    private void Filter()
    {
        var query = Query.Trim();
        bool Contains(string text) => text.Contains(query, StringComparison.OrdinalIgnoreCase);
        bool Matches(ServiceRowViewModel r) =>
            (Group is null or AllGroups || r.Group == Group) && (Type is null or AllTypes || r.Type == Type) &&
            (State is null or AllStates || r.Status == State || r.Process == State || r.Link == State) &&
            (query.Length == 0 || Contains(r.Name) || Contains(r.Group) || Contains(r.Type) || Contains(r.Machine) ||
                Contains(r.Id.ToString()) || Contains(r.Process) || Contains(r.Link) || Contains(r.Status));
        HasFilters = OnlyProblems || query.Length != 0 || Group is not (null or AllGroups) ||
            Type is not (null or AllTypes) || State is not (null or AllStates);
        var matches = _all.Where(Matches).ToArray();
        AllLabel = $"Všechny  {matches.Length}";
        ProblemLabel = $"{(Live ? "Problémy" : "Dřívější problémy")}  {matches.Count(r => r.Problem)}";
        var visible = OnlyProblems ? matches.Where(r => r.Problem).ToArray() : matches;
        // Keep the list, realized containers, scroll offset and selection across telemetry ticks.
        var wanted = visible.ToHashSet();
        for (var i = Rows.Count - 1; i >= 0; --i)
            if (!wanted.Contains(Rows[i])) Rows.RemoveAt(i);
        for (var i = 0; i < visible.Length; ++i)
        {
            if (i < Rows.Count && Rows[i] == visible[i]) continue;
            var old = Rows.IndexOf(visible[i]);
            if (old >= 0) Rows.Move(old, i);
            else Rows.Insert(i, visible[i]);
        }
        if (Selected != null && !wanted.Contains(Selected)) Selected = null;
        Empty = Rows.Count == 0;
    }
}
