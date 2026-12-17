using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

// Shared by the authenticated workspace. Store only human-readable, scoped observations.
// Repeated telemetry, timestamps and changing player counts are not events.
public sealed partial class OperationsConsole : ObservableObject
{
    internal const int Capacity = 1500;
    private sealed record State(ServiceTarget Target, Guid? Registration, Guid? Process, long? Link,
        ServiceHealth Health, string Status, string Issues, string Mode, string RegistrationText);
    private readonly List<ConsoleEvent> _lines = [];
    [ObservableProperty] private ObservableCollection<ConsoleEvent> events = [];
    private long _sequence, _pausedAfter, _filterStart;
    private readonly HashSet<long> _resolvedDuringPause = [];
    private DateTimeOffset _pausedAt;
    internal int SessionRevision { get; private set; }
    private readonly Dictionary<uint, State> _states = [];
    private MonitoringSource? _source;
    private AgentLink? _agent;
    private Guid _epoch;
    private string? _access;
    private ConsoleEvent[]? _frozen;
    private DateTimeOffset _time;

    [ObservableProperty] private string search = "", count = "", pauseText = "", day = "";
    [ObservableProperty] private bool paused, problemsOnly, hasEvents, hasHistory;
    [ObservableProperty] private ConsoleEvent? selectedEvent;
    public string Text => Format(Events);
    internal static string Format(IEnumerable<ConsoleEvent> events) =>
        string.Join(Environment.NewLine, events.Select(e => e.Format()));
    internal string Export(bool json) => json ? JsonSerializer.Serialize(Events) : Text;
    [ObservableProperty] private ConsoleService[] services = [];
    // The target of a reviewed action is independent of the optional log filter.
    [ObservableProperty] private ConsoleService? selected;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Heading), nameof(HasFilter))]
    private ConsoleService? logService;
    public bool HasFilter => LogService != null || ProblemsOnly || _log != null;
    public string Heading => (_log?.Component == true ? _log.Argument :
        LogService == null ? "Instance" : $"{TerminalCommand.GroupName(LogService)} / {LogService.Row.Name}") +
        (_log?.Level == "error" ? " · error" : "") + (_log?.Last is int n ? $" · last {n}" : "") +
        (_log?.Since is { } span ? $" · {span.TotalMinutes}m" : "") + (_log?.Find is { } term ? $" · {term}" : "");

    private static string Clean(string value) =>
        new(value.Take(320).Select(c => char.IsControl(c) || c is '\u2028' or '\u2029' ||
            char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ? ' ' : c).ToArray());

    private static string Name(ServiceRowViewModel row) =>
        Clean(row.GroupId == 0 ? row.Name : $"{row.ServiceGroup} / {row.Name}");

    private bool Visible(ConsoleEvent item)
    {
        if (item.Sequence <= _clearedThrough || !item.Matches(LogService?.Target.Id, ProblemsOnly, Search.Trim())) return false;
        if (item.Prompt || item.Response) return !HasFilter || item.Sequence > _filterStart;
        if (_log == null) return true;
        if (_log.Argument == "agent" && item.Kind != "AGENT" && !item.Kind.StartsWith("PROBE", StringComparison.Ordinal) ||
            _log.Argument == "orchestrator" && (item.Kind != "CONNECTION" || item.ServiceId != 0) ||
            _log.Level == "error" && !item.Error ||
            _log.Since is { } span && (Paused ? _pausedAt : _time) - item.At > span) return false;
        return _log.Find == null || item.Matches(null, false, _log.Find);
    }

    private void Write(string kind, string message, uint id = 0, bool attention = false,
        DateTimeOffset? at = null, Guid? operation = null, uint? subject = null, bool missingRegistration = false, string? prompt = null, string? highlight = null)
    {
        var target = id == 0 ? null : Services.FirstOrDefault(x => x.Target.Id == id)?.Row;
        if (target == null && id != 0) return;
        var related = subject is > 0 && subject != id ? Services.FirstOrDefault(x => x.Target.Id == subject)?.Row : null;
        var row = related ?? target;
        var item = new ConsoleEvent(++_sequence, (at ?? _time).ToLocalTime(), kind, row?.Id ?? 0,
            prompt ?? (row == null ? "4Open" : Name(row)), Clean(message), attention, operation,
            operation != null ? id : null, related != null && target != null ? Name(target) : null, missingRegistration,
            ShortName: row == null ? null : Clean(Address(row)), Highlight: highlight == null ? null : Clean(highlight));
        if (_lines.Count == Capacity)
        {
            if (!Paused && Events.Count > 0 && Events[0] == _lines[0]) Events.RemoveAt(0);
            _lines.RemoveAt(0);
        }
        _lines.Add(item);
        if (!Paused && Visible(item))
        {
            Events.Add(item);
            if (_log?.Last is int limit && !item.Prompt && !item.Response)
            {
                var rows = Events.Where(e => !e.Prompt && !e.Response);
                if (rows.Count() > limit) Events.Remove(rows.First());
            }
        }
    }

    private bool ResolveRegistration(Guid operation, uint service, DateTimeOffset at)
    {
        var index = _lines.FindLastIndex(e => e.OperationId == operation && e.ServiceId == service &&
            e.MissingRegistration && !e.Resolved);
        if (index < 0) return false;
        var old = _lines[index];
        _lines[index] = old with { ResolvedAt = at.ToLocalTime() };
        if (Paused)
        {
            if (old.Sequence <= _pausedAfter) _resolvedDuringPause.Add(old.Sequence);
            return true;
        }
        var visible = Events.IndexOf(old);
        if (visible >= 0 && Visible(_lines[index])) Events[visible] = _lines[index];
        else if (visible >= 0 || Visible(_lines[index])) Refresh();
        return true;
    }

    private void UpdateCount()
    {
        HasHistory = _lines.Count > 0;
        ShowIntro = !Monitoring && _clearedThrough == 0 && !HasFilter && Search.Length == 0 && Events.Count <= 18;
        HasEvents = Events.Count > 0;
        Count = $"Rows {Events.Count} / {_frozen?.Length ?? _lines.Count}";
        if (Paused)
        {
            var waiting = _lines.Count(x => x.Sequence > _pausedAfter && Visible(x));
            var changed = Events.Count(x => _resolvedDuringPause.Contains(x.Sequence));
            ResumeLabel = $"Resume · {waiting} new";
            PauseText = $"Paused {_pausedAt:HH:mm:ss}  ·  New {waiting}" +
                (changed > 0 ? $"  ·  Resolved {changed}" : "");
        }
        else { PauseText = ""; ResumeLabel = "Resume"; }
    }

    private void Refresh()
    {
        SelectedEvent = null;
        var source = _frozen ?? (IEnumerable<ConsoleEvent>)_lines;
        var visible = source.Where(Visible);
        if (_log?.Last is int limit)
        {
            var first = visible.Where(e => !e.Prompt && !e.Response).TakeLast(limit).FirstOrDefault();
            if (first != null) visible = visible.Where(e => e.Prompt || e.Response || e.Sequence >= first.Sequence);
        }
        Events = new(visible);
        UpdateCount();
    }

    partial void OnSearchChanged(string value) => Refresh();
    partial void OnProblemsOnlyChanged(bool value)
    {
        if (_log?.Level == "error")
        {
            _log = null;
            OnPropertyChanged(nameof(Heading));
        }
        _filterStart = _sequence;
        OnPropertyChanged(nameof(HasFilter));
        Refresh();
    }

    partial void OnLogServiceChanged(ConsoleService? value)
    {
        _filterStart = _sequence;
        Refresh();
    }

    [RelayCommand]
    private void TogglePause()
    {
        Paused = !Paused;
        if (!Paused) _monitor?.Resume();
        _frozen = Paused ? _lines.ToArray() : null;
        _resolvedDuringPause.Clear();
        _pausedAfter = _sequence;
        _pausedAt = _time.ToLocalTime();
        if (Paused) UpdateCount();
        else Refresh();
    }

    [RelayCommand]
    private void Clear()
    {
        _resolvedDuringPause.Clear();
        _lines.Clear();
        _clearedThrough = 0;
        ResetInput();
        Paused = false;
        _frozen = null;
        Refresh();
    }

    internal void Reset()
    {
        CloseMonitor();
        _systemHistory.Clear();
        SessionRevision++;
        _source = null;
        _lastLive = null;
        Reconnecting = false;
        ConnectionLabel = ReadySummary = "";
        _agent = null;
        _access = null;
        _epoch = default;
        _states.Clear();
        Services = [];
        _log = null;
        Clear();
        Selected = null;
        LogService = null;
        ServiceSummary = PlayerSummary = WarningSummary = Countdown = "";
        HasWarnings = false;
        Search = Day = Started = "";
        ProblemsOnly = false;
    }

    internal void Observe(MonitoringFrame frame, IReadOnlyList<ServiceRowViewModel> rows, string access)
    {
        if (_access != null && _access != access) Reset();
        _access = access;
        _time = frame.ServerNow;
        if (Started == "") Started = _time.ToLocalTime().ToString("d. M. yyyy  ·  HH:mm:ss");
        var day = _time.ToLocalTime().ToString("d. M. yyyy");
        if (Day.Length != 0 && Day != day) Write("DATE", day);
        Day = day;
        if (_epoch != default && _epoch != frame.Cursor.ServerEpoch)
        {
            _states.Clear();
            _lastLive = null;
            foreach (var item in Services) { item.PendingAction = null; item.Registration = null; item.StoppedAt = null; item.ProcessMeasured = null; }
            Write("CONNECTION", "New Orchestrator session.");
        }
        _epoch = frame.Cursor.ServerEpoch;
        if (_source != frame.Source)
        {
            Write("CONNECTION", frame.Source switch
            {
                MonitoringSource.Live => _source == null ? "Connected to Orchestrator." : "Live monitoring resumed.",
                MonitoringSource.Delayed => "Monitoring data delayed.",
                MonitoringSource.Synchronizing => "Synchronizing services.",
                _ => "Connection lost. Waiting to reconnect."
            }, attention: frame.Source is MonitoringSource.Offline or MonitoringSource.Delayed);
            _source = frame.Source;
        }
        var sorted = rows.OrderBy(r => r.GroupId == 0).ThenBy(r => r.GroupId).ThenBy(r => r.Target.Type)
            .ThenBy(r => r.Target.Number).ToArray();
        if (Services.Length != sorted.Length || Services.Where((s, i) => s.Row != sorted[i] || s.Target != sorted[i].Target).Any())
        {
            var original = Selected?.Target;
            var filter = LogService?.Target;
            var existing = Services.ToDictionary(s => s.Target);
            Services = sorted.Select(row => new ConsoleService(row)
            {
                Registration = existing.GetValueOrDefault(row.Target)?.Registration,
                StoppedAt = existing.GetValueOrDefault(row.Target)?.StoppedAt,
                PendingAction = existing.GetValueOrDefault(row.Target)?.PendingAction
            }).ToArray();
            Selected = Services.FirstOrDefault(s => s.Target == original);
            LogService = Services.FirstOrDefault(s => s.Target == filter);
            foreach (var key in _states.Keys.Where(id => Services.All(r => r.Target.Id != id)).ToArray()) _states.Remove(key);
        }
        foreach (var service in Services)
        {
            service.Live = frame.Source == MonitoringSource.Live;
            if (!service.Live) continue;
            if (service.Row.IsPatch && frame.Services.TryGetValue(service.Target.Id, out var patch) &&
                frame.AgentFor(patch) is { Link: AgentLink.Live, LastReportUtc: { } at, Process: not AgentProcess.Unknown } report)
            {
                service.ProcessMeasured = at.AddMilliseconds(-report.SampleAgeMs);
                if (service.StoppedAt < service.ProcessMeasured) service.StoppedAt = null;
            }
            ObserveRegistration(frame, service);
        }
        UpdateSummary(frame);
        if (frame.Source == MonitoringSource.Live)
        {
            var agent = frame.Agent?.Link ?? frame.AgentServices.Values.FirstOrDefault()?.Link;
            if (agent != null && _agent != agent)
            {
                Write("AGENT", agent switch
                {
                    AgentLink.Live => "Agent connected.", AgentLink.Delayed => "Agent reports delayed.",
                    AgentLink.Synchronizing => "Agent synchronizing services.", AgentLink.Offline => "Agent offline.",
                    _ => "Agent connection unverified."
                }, attention: agent is not (AgentLink.Live or AgentLink.Synchronizing));
                _agent = agent;
            }
            var initial = _states.Count == 0;
            if (initial && Services.Length != 0) InitialStatus();
            foreach (var row in sorted)
                if (frame.Services.TryGetValue(row.Id, out var service)) ObserveService(frame, row, service, initial);
        }
        if (!Paused && _log?.Since != null && Events.Any(e => !Visible(e))) Refresh();
        UpdateCount();
    }

    private void ObserveService(MonitoringFrame frame, ServiceRowViewModel row, Service service, bool initial)
    {
        var item = Services.First(s => s.Target.Id == row.Id);
        var registration = item.RegistrationState switch
        {
            "MISSING" => "World registration missing", "CONFIRMED" => "World registration confirmed", _ => ""
        };
        var issues = string.Join(". ", row.Issues.Select(i => TerminalHealth.Issue(i.Problem.Code)));
        var mode = service.Automation is { } rule
            ? $"Recovery {(rule.Recovery ? "on" : "off")} · Maintenance {(rule.Maintenance ? "on" : "off")}" : "";
        var state = new State(row.Target, service.Binding?.RegisteredId, service.Binding?.ProcessIdentity, service.LinkGeneration,
            row.Health, row.NavigationStatus, issues, mode, registration);
        var last = _states.GetValueOrDefault(service.Id);
        if (last == state) return;
        _states[service.Id] = state;
        var warning = item.NeedsAttention;
        if (!initial && (last == null || last.Target != row.Target || last.Registration != state.Registration ||
            last.Status != state.Status || last.Issues != issues || last.Health != row.Health))
        {
            var detail = issues.Length > 0 ? issues : item.Status;
            if (issues.Length == 0 && service.LinkState == "NotConfigured") detail += " · Control channel not configured";
            Write(row.Outage ? "FAILURE" : warning ? "WARNING" : "STATE", detail, row.Id, warning);
        }
        else if (last?.Process != null && state.Process != null && last.Process != state.Process)
            Write("PROCESS", "Process identity changed.", row.Id);
        if (last != null && state.Link > last.Link && service.LinkState == "Connected")
            Write("CONNECTION", "Control channel reconnected.", row.Id);
        if (last != null && last.Mode != mode && mode.Length > 0) Write("MODE", mode, row.Id);
        if (item.Registration?.Operation == null && last?.RegistrationText != registration && registration.Length > 0)
            Write("WORLD", registration, row.Id, item.Missing);
    }

    internal void Submit(Guid operation, ServiceActionPlan plan, DateTimeOffset now)
    {
        if (_access == null) return;
        _time = now;
        // Keep the entire operation visible, even when the previous query was for another service.
        if (_log != null || ProblemsOnly || LogService != null && LogService.Target.Id != plan.ServiceId) ResetFilter();
        foreach (var target in Services.Where(s => s.Target.Id == plan.ServiceId)) target.PendingAction = operation;
        UpdateWarnings();
        Write("SUBMIT", $"{plan.Action} requested.", plan.ServiceId, operation: operation);
        UpdateCount();
    }

    internal void Report(HistoryRow row, HistoryRow? previous, uint serviceId, DateTimeOffset now, ServiceVerificationScope? scope = null)
    {
        if (_access == null) return;
        _time = now;
        void Log(string kind, string message, bool attention = false, DateTimeOffset? at = null) =>
            Write(kind, message, serviceId, attention, at, row.Id);
        var p = row.Progress;
        var old = previous?.Progress;
        foreach (var item in Services)
        {
            if (row.Pending && item.Target.Id == serviceId) item.PendingAction = row.Id;
            else if (!row.Pending && item.PendingAction == row.Id) item.PendingAction = null;
            if (p?.Verification is { } result && result.Checks.FirstOrDefault(s => s.ServiceId == item.Target.Id &&
                s.Kind == VerificationKind.Registration && s.State is VerificationState.Confirmed or VerificationState.Missing) is { } step)
            {
                var generation = scope?.Maps.FirstOrDefault(m => m.Id == item.Target.Id)?.PreviousGeneration;
                UpdateRegistration(item, new(result.EvaluatedAt, step.State == VerificationState.Missing, row.Id,
                    result.Readiness == ServiceReadiness.Pending, scope?.WorldLink, generation));
            }
            else if (!row.Pending && item.Registration is { Pending: true } evidence && evidence.Operation == row.Id)
                item.Registration = evidence with { Pending = false };
        }
        UpdateWarnings();
        if (p == null)
        {
            if (row.Status == "Ověřuji výsledek" || !row.Pending)
                Log(row.Pending ? "WAIT" : row.Status is "Failed" or "Rejected" ? "FAILURE" : "WARNING", row.TerminalDetail ?? (row.Pending ? "No reply. Checking by ID without resubmitting." : row.Detail), !row.Pending);
        }
        else
        {
            if (old == null) Log("ACCEPTED", "Orchestrator accepted the request.", at: p.AcceptedUtc);
            if (old?.StartedUtc == null && p.StartedUtc != null && p.ServiceId != 0)
                Log("EXEC", "Execution started.", at: p.StartedUtc);
            if (old?.CommandState != p.CommandState && p.CommandState != "Accepted")
                Log(p.CommandState == "Applied" ? "EXEC" : p.CommandState is "Failed" or "Rejected" ? "FAILURE" : "WARNING",
                    p.CommandState == "Applied" ? "Execution completed." : row.TerminalDetail ?? TerminalHealth.Execution(p.CommandState),
                    p.CommandState != "Applied", p.CompletedUtc);
            if (p.Verification is { } check)
            {
                foreach (var step in check.Checks)
                {
                    if (old?.Verification?.Checks.Any(s => s.Kind == step.Kind && s.ServiceId == step.ServiceId && s.State == step.State) == true) continue;
                    var warning = step.State is VerificationState.Changed or VerificationState.Missing;
                    var recovered = step.Kind == VerificationKind.Registration && step.State == VerificationState.Confirmed &&
                        old?.Verification?.Checks.Any(s => s.ServiceId == step.ServiceId && s.Kind == step.Kind &&
                            s.State == VerificationState.Missing) == true;
                    var message = TerminalHealth.Check(step);
                    Write(warning ? "WARNING" : recovered ? "RESTORED" : step.State == VerificationState.Confirmed ? "CHECK" : "INFO", message,
                        serviceId, warning, step.MeasuredUtc, row.Id, step.ServiceId,
                        step.Kind == VerificationKind.Registration && step.State == VerificationState.Missing);
                }
                if (old?.Verification?.Readiness != check.Readiness)
                    Log(check.Readiness == ServiceReadiness.Failed ? "FAILURE" : p.RequiresAttention ? "WARNING" : p.Pending ? "WAIT" : check.Readiness == ServiceReadiness.ProcessOnly ? "INFO" : "DONE",
                        TerminalHealth.Summary(check.Readiness), p.RequiresAttention, check.EvaluatedAt);
            }
        }
        UpdateCount();
    }
}

public sealed partial class Workspace
{
    public OperationsConsole Output { get; } = new();

    private void OpenConsole() => OpenModule(8);
}
