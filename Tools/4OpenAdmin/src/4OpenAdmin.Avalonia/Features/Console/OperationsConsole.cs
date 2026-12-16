using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

public sealed partial class ConsoleService(ServiceRowViewModel row, string? section) : ObservableObject
{
    public ServiceRowViewModel Row { get; } = row;
    public string? Section { get; } = section;
    internal ServiceTarget Target { get; } = row.Target;
    [ObservableProperty] private bool selected;
}

// Shared by the authenticated workspace. Store only human-readable, scoped observations.
// Repeated telemetry, timestamps and changing player counts are not events.
public sealed partial class OperationsConsole : ObservableObject
{
    internal const int Capacity = 1500;
    private sealed record Line(uint Id, string Prefix, string Name, string Message, bool Attention);
    private sealed record State(ServiceTarget Target, Guid? Registration, Guid? Process, long? Link,
        ServiceHealth Health, string Status, string Issues, string Mode, string RegistrationText);
    private readonly Queue<Line> _lines = new();
    private readonly Dictionary<uint, State> _states = [];
    private MonitoringSource? _source;
    private AgentLink? _agent;
    private Guid _epoch;
    private string? _access;
    private Line[]? _frozen;
    private int _waiting;
    private bool _dirty;
    private DateTimeOffset _time;

    [ObservableProperty] private string text = "", search = "", count = "", pauseText = "", day = "";
    [ObservableProperty] private bool paused, problemsOnly;
    [ObservableProperty] private ConsoleService[] services = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Heading), nameof(Title), nameof(HasSelection))]
    private ConsoleService? selected;
    public bool HasSelection => Selected != null;
    public string Title => Selected?.Row.DisplayTitle ?? "Provozní konzole";
    public string Heading => Selected == null ? "Celá instance" : $"{Selected.Row.ServiceGroup}  /  {Selected.Row.Name}";

    private static string Clean(string value) =>
        new(value.Take(320).Select(c => char.IsControl(c) || c is '\u2028' or '\u2029' ||
            char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ? ' ' : c).ToArray());

    private void Write(string kind, string message, uint id = 0, bool attention = false, DateTimeOffset? at = null)
    {
        var row = id == 0 ? null : Services.FirstOrDefault(x => x.Target.Id == id)?.Row;
        if (row == null && id != 0) return;
        var name = row == null ? "4Open" : row.GroupId == 0 ? row.Name : $"{row.ServiceGroup} / {row.Name}";
        var time = (at ?? _time).ToLocalTime();
        if (_lines.Count == Capacity) _lines.Dequeue();
        _lines.Enqueue(new(id, $"[{time:HH:mm:ss}]  {kind,-8}  ", Clean(name), Clean(message), attention));
        if (Paused) PauseText = $"Pozastaveno  ·  Nové řádky {++_waiting}";
        _dirty = true;
    }

    private void Redraw()
    {
        if (!_dirty) return;
        _dirty = false;
        IEnumerable<Line> source = _frozen ?? (IEnumerable<Line>)_lines;
        var query = Search.Trim();
        var shown = source.Where(x => (Selected == null || x.Id == Selected.Target.Id) &&
            (!ProblemsOnly || x.Attention))
            .Select(x => x.Prefix + (Selected == null ? x.Name + "  ·  " : "") + x.Message)
            .Where(x => query.Length == 0 || x.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        Text = string.Join(Environment.NewLine, shown);
        Count = $"Řádků {shown.Length} / {_frozen?.Length ?? _lines.Count}";
    }

    private void Refresh() { _dirty = true; Redraw(); }
    partial void OnSearchChanged(string value) => Refresh();
    partial void OnProblemsOnlyChanged(bool value) => Refresh();
    partial void OnSelectedChanged(ConsoleService? value)
    {
        foreach (var item in Services) item.Selected = item == value;
        Refresh();
    }

    [RelayCommand]
    private void Filter(ConsoleService? item)
    {
        if (item == null || Services.Contains(item)) Selected = item;
    }

    [RelayCommand]
    private void TogglePause()
    {
        Paused = !Paused;
        _frozen = Paused ? _lines.ToArray() : null;
        _waiting = 0;
        PauseText = Paused ? "Výpis pozastaven" : "";
        Refresh();
    }

    [RelayCommand]
    private void Clear()
    {
        _lines.Clear();
        if (Paused) TogglePause();
        Refresh();
    }

    internal void Reset()
    {
        _source = null;
        _agent = null;
        _access = null;
        _epoch = default;
        _states.Clear();
        Services = [];
        Clear();
        Selected = null;
        Search = Day = "";
        ProblemsOnly = false;
    }

    internal void Observe(MonitoringFrame frame, IReadOnlyList<ServiceRowViewModel> rows, string access)
    {
        if (_access != null && _access != access) Reset();
        _access = access;
        _time = frame.ServerNow;
        var day = _time.ToLocalTime().ToString("d. M. yyyy");
        if (Day.Length != 0 && Day != day) Write("DATUM", day);
        Day = day;
        if (_epoch != default && _epoch != frame.Cursor.ServerEpoch)
        {
            _states.Clear();
            Write("SPOJENÍ", "Orchestrátor zahájil novou relaci.");
        }
        _epoch = frame.Cursor.ServerEpoch;
        if (_source != frame.Source)
        {
            Write("SPOJENÍ", frame.Source switch
            {
                MonitoringSource.Live => _source == null ? "Připojeno k Orchestrátoru." : "Příjem aktuálních dat obnoven.",
                MonitoringSource.Delayed => "Data přicházejí se zpožděním.",
                MonitoringSource.Synchronizing => "Probíhá synchronizace služeb.",
                _ => "Spojení přerušeno. Čekáme na obnovení."
            }, attention: frame.Source is MonitoringSource.Offline or MonitoringSource.Delayed);
            _source = frame.Source;
        }
        var sorted = rows.OrderBy(r => r.GroupId == 0).ThenBy(r => r.GroupId).ThenBy(r => r.Target.Type)
            .ThenBy(r => r.Target.Number).ToArray();
        if (Services.Length != sorted.Length || Services.Where((s, i) => s.Row != sorted[i] || s.Target != sorted[i].Target ||
            s.Section != Section(i)).Any())
        {
            var original = Selected?.Target;
            Services = sorted.Select((row, i) => new ConsoleService(row, Section(i))).ToArray();
            Selected = Services.FirstOrDefault(s => s.Target == original);
            foreach (var key in _states.Keys.Where(id => Services.All(r => r.Target.Id != id)).ToArray()) _states.Remove(key);
        }
        string? Section(int i) => i == 0 || sorted[i - 1].GroupId != sorted[i].GroupId ? sorted[i].ServiceGroup : null;
        if (frame.Source == MonitoringSource.Live)
        {
            var agent = frame.Agent?.Link ?? frame.AgentServices.Values.FirstOrDefault()?.Link;
            if (agent != null && _agent != agent)
            {
                Write("AGENT", agent switch
                {
                    AgentLink.Live => "Agent je připojený.", AgentLink.Delayed => "Hlášení agenta mají zpoždění.",
                    AgentLink.Synchronizing => "Agent synchronizuje služby.", AgentLink.Offline => "Agent je odpojený.",
                    _ => "Spojení agenta nelze ověřit."
                }, attention: agent is not (AgentLink.Live or AgentLink.Synchronizing));
                _agent = agent;
            }
            foreach (var row in sorted)
                if (frame.Services.TryGetValue(row.Id, out var service)) ObserveService(frame, row, service);
        }
        if (!Paused) Redraw();
    }

    private void ObserveService(MonitoringFrame frame, ServiceRowViewModel row, Service service)
    {
        var registration = "";
        if (row.IsMap)
        {
            var worlds = frame.Services.Values.Where(x => x.GroupId == service.GroupId && x.TypeId == (byte)InstanceServiceKind.World).Take(2).ToArray();
            if (worlds is [var world] && frame.Samples.TryGetValue(world.Id, out var sample) &&
                WorldRegistration.IsCurrent(world, sample, frame.ServerNow, service.ConnectedAtUtc))
                registration = sample.RegisteredMaps!.Any(m => m.InstanceId == service.InstanceId)
                    ? "Registrace ve Worldu potvrzena" : "Registrace ve Worldu chybí";
        }
        var issues = string.Join(". ", row.Issues.Select(i => i.Title));
        var mode = row.HasAutomation ? row.Restart : "";
        var state = new State(row.Target, service.Binding?.RegisteredId, service.Binding?.ProcessIdentity, service.LinkGeneration,
            row.Health, row.NavigationStatus, issues, mode, registration);
        var last = _states.GetValueOrDefault(service.Id);
        if (last == state) return;
        _states[service.Id] = state;
        var warning = row.HasIssue || row.Outage || row.Caution;
        if (last == null || last.Target != row.Target || last.Registration != state.Registration ||
            last.Status != state.Status || last.Issues != issues || last.Health != row.Health)
        {
            var detail = issues.Length > 0 ? issues : row.StateLabel;
            if (issues.Length == 0 && service.LinkState == "NotConfigured") detail += " · CT nenastaveno";
            Write(warning ? "POZOR" : "STAV", detail, row.Id, warning);
        }
        else if (last.Process != null && state.Process != null && last.Process != state.Process)
            Write("PROCES", "Změnila se identita procesu.", row.Id);
        if (last != null && state.Link > last.Link && service.LinkState == "Connected")
            Write("SPOJENÍ", "Navázáno nové spojení CT.", row.Id);
        if (last != null && last.Mode != mode && mode.Length > 0) Write("REŽIM", mode, row.Id);
        if (last?.RegistrationText != registration && registration.Length > 0)
            Write("WORLD", registration, row.Id, registration.EndsWith("chybí", StringComparison.Ordinal));
    }

    internal void Submit(ServiceActionPlan plan, string action, DateTimeOffset now)
    {
        if (_access == null) return;
        _time = now;
        Write("POKYN", $"Odesíláme pokyn „{action}“.", plan.ServiceId);
        if (!Paused) Redraw();
    }

    internal void Report(HistoryRow row, HistoryRow? previous, uint serviceId, DateTimeOffset now)
    {
        if (_access == null) return;
        _time = now;
        var p = row.Progress;
        var old = previous?.Progress;
        if (p == null)
        {
            if (row.Status == "Ověřuji výsledek" || !row.Pending)
                Write(row.Pending ? "ČEKÁNÍ" : "POZOR", row.Detail, serviceId, !row.Pending);
        }
        else
        {
            if (old == null) Write("PŘIJATO", "Orchestrátor přijal požadavek.", serviceId, at: p.AcceptedUtc);
            if (old?.StartedUtc == null && p.StartedUtc != null && p.ServiceId != 0)
                Write("ZÁSAH", "Zahájeno provádění příkazu.", serviceId, at: p.StartedUtc);
            if (old?.CommandState != p.CommandState && p.CommandState != "Accepted")
                Write(p.CommandState == "Applied" ? "ZÁSAH" : "POZOR",
                    p.CommandState == "Applied" ? "Příkaz proveden." : row.Caption + " · " + row.Summary.Split('\n').Last(),
                    serviceId, p.CommandState != "Applied", p.CompletedUtc);
            if (p.Verification is { } check)
            {
                foreach (var step in check.Checks)
                {
                    if (old?.Verification?.Checks.Any(s => s.Kind == step.Kind && s.ServiceId == step.ServiceId && s.State == step.State) == true) continue;
                    var warning = step.State is VerificationState.Changed or VerificationState.Missing;
                    Write(warning ? "POZOR" : "KONTROLA", VerificationText.Check(step), serviceId, warning, step.MeasuredUtc);
                }
                if (old?.Verification?.Readiness != check.Readiness)
                    Write(p.RequiresAttention ? "POZOR" : p.Pending ? "ČEKÁNÍ" : "HOTOVO",
                        VerificationText.Summary(check), serviceId, p.RequiresAttention, check.EvaluatedAt);
            }
        }
        if (!Paused) Redraw();
    }
}

public sealed partial class Workspace
{
    public OperationsConsole Output { get; } = new();

    [RelayCommand]
    private void OpenConsole() => OpenModule(8);

    [RelayCommand]
    private void ConsoleDetail()
    {
        if (Output.Selected is { } item && !InspectTarget(item.Target.Id, expected: item.Target))
            Message = "Vybraná služba už není dostupná.";
    }
}
