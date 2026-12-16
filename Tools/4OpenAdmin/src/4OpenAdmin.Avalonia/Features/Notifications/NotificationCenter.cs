using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

public enum NotificationKind { Connection, Service, Operation, Announcement, Channel }
public enum NotificationSeverity { Warning, Error, Resolved }

public sealed record NotificationEntry(Guid Id, NotificationKind Kind, NotificationSeverity Severity,
    DateTimeOffset Changed, string Title, string Context, string Status, bool Active, bool Unread,
    uint ServiceId = 0, Guid OperationId = default)
{
    internal byte Group { get; init; }
    internal byte Channel { get; init; }
    internal ServiceProblem? Problem { get; init; }
    internal bool Dependencies { get; init; }
    internal bool Acknowledged { get; init; }
    public string DisplayStatus => Acknowledged && Active && Status == "Aktivní" ? "Vzato na vědomí" : Status;
    public string Time => Changed.ToLocalTime().ToString("HH:mm");
    public string AccessibleName => $"{(Unread ? "Nepřečtené" : "Přečtené")}. {Title}. {Context}. {DisplayStatus}. {Time}";
    public bool Error => Severity == NotificationSeverity.Error;
    public bool Resolved => Severity == NotificationSeverity.Resolved;
    public bool Result => Kind is NotificationKind.Operation or NotificationKind.Announcement;
}

// One instance per workspace. All inputs are delivered on the same thread as Workspace.Tick.
internal sealed class NotificationCenter
{
    private readonly List<NotificationEntry> _entries = [];
    private readonly Dictionary<(uint, ServiceProblem), NotificationEntry> _issues = [];
    private readonly Dictionary<uint, NotificationEntry> _active = [];
    private readonly Dictionary<uint, (long? Link, DateTimeOffset Time)> _recovering = [];
    private readonly HashSet<(NotificationKind Kind, Guid Id)> _pending = [];
    private NotificationEntry? _connection;
    private DateTimeOffset _lostAt;
    private MonitoringFrame? _last;
    private bool _initialized;
    private bool _dirty;
    internal IReadOnlyList<NotificationEntry> Entries => _entries;
    internal event Action? Changed;

    private void Publish()
    {
        if (!_dirty) return;
        int closed = 0;
        _entries.RemoveAll(x => !x.Active && ++closed > 100);
        _dirty = false;
        Changed?.Invoke();
    }

    private void Put(NotificationEntry item, NotificationEntry? previous = null, bool promote = true)
    {
        if (previous == item) return;
        if (previous != null && !promote) _entries[_entries.IndexOf(previous)] = item;
        else
        {
            if (previous != null) _entries.Remove(previous);
            _entries.Insert(0, item);
        }
        if (item.Kind == NotificationKind.Connection) _connection = item.Active ? item : null;
        if (item.Kind == NotificationKind.Service)
        {
            if (item.Problem is { } problem)
            {
                var key = (item.ServiceId, problem);
                if (item.Active) _issues[key] = item;
                else _issues.Remove(key);
            }
            else if (item.Active) _active[item.ServiceId] = item;
            else _active.Remove(item.ServiceId);
        }
        _dirty = true;
    }

    internal void Acknowledge(NotificationEntry item)
    {
        if (item.Kind != NotificationKind.Service) { Read(item.Id); return; }
        Put(item with { Unread = false, Acknowledged = item.Active }, item, false);
        Publish();
    }

    internal void Read(Guid? id = null)
    {
        foreach (var item in _entries.Where(x => x.Unread && (id == null || x.Id == id)).ToArray())
            Put(item with { Unread = false }, item, false);
        Publish();
    }

    internal void Clear()
    {
        _entries.Clear();
        _pending.Clear();
        ResetMonitoring();
        _dirty = true;
        Publish();
    }

    private void ResetMonitoring()
    {
        _last = null;
        _initialized = false;
        _connection = null;
        _active.Clear();
        _issues.Clear();
        _recovering.Clear();
        _dirty |= _entries.RemoveAll(x => !x.Result) > 0;
    }

    // Channel numbers are local to each realm. Selection has no effect on active evidence.
    // Losing the feed removes the warning without manufacturing a recovery event.
    internal void UpdateChannels(RealmPanel realms)
    {
        var problems = realms.Conflicts.ToDictionary(x => (x.Group, x.Info.Channel.Id), x => x.Info);
        _dirty |= _entries.RemoveAll(x => x.Kind == NotificationKind.Channel &&
            !problems.ContainsKey((x.Group, x.Channel))) > 0;
        foreach (var ((group, id), channel) in problems)
        {
            var previous = _entries.FirstOrDefault(x => x.Kind == NotificationKind.Channel && x.Group == group && x.Channel == id);
            var context = $"{realms.Name(group)} · Přihlášení kanál nabízí, mapové služby ho nehlásí.";
            var title = $"{channel.Name} vyžaduje kontrolu";
            if (previous != null) Put(previous with { Title = title, Context = context }, previous, false);
            else Put(new(Guid.NewGuid(),NotificationKind.Channel,NotificationSeverity.Warning,realms.Frame!.ServerNow,
                title,context,"Aktivní",true,true) { Group = group, Channel = id });
        }
        Publish();
    }

    internal void Update(MonitoringFrame frame, bool monitor, bool operations, bool game,
        IReadOnlyList<ServiceRowViewModel>? rows = null)
    {
        bool Revoked(NotificationKind kind) => kind == NotificationKind.Operation ? !operations :
            kind == NotificationKind.Announcement && !game;
        if (!operations || !game)
        {
            _pending.RemoveWhere(x => Revoked(x.Kind));
            _dirty |= _entries.RemoveAll(x => Revoked(x.Kind)) > 0;
        }
        if (!monitor) ResetMonitoring();
        else Observe(frame, rows);
        Publish();
    }

    private void Observe(MonitoringFrame frame, IReadOnlyList<ServiceRowViewModel>? rows)
    {
        if (_last is { } last)
        {
            if (frame.Generation < last.Generation) return;
            if (last.Cursor.ServerEpoch != frame.Cursor.ServerEpoch) ResetMonitoring();
            else if (frame.Generation == last.Generation &&
                (frame.Cursor.Sequence < last.Cursor.Sequence || frame.SampleSequence < last.SampleSequence)) return;
        }
        // Expire old incidents before rendering an offline state or a reused numeric ID.
        if (rows != null)
        {
            var visible = rows.Select(r => r.Id).ToHashSet();
            bool Expired(uint id) => !visible.Contains(id) ||
                _last != null && _last.Services.TryGetValue(id, out var old) && !ServiceTarget.From(old).Matches(frame);
            foreach (var id in _active.Keys.Where(Expired).ToArray())
            {
                _recovering.Remove(id);
                _active.Remove(id);
            }
            foreach (var key in _issues.Keys.Where(x => Expired(x.Item1)).ToArray()) _issues.Remove(key);
            _dirty |= _entries.RemoveAll(x => x.Kind == NotificationKind.Service && Expired(x.ServiceId)) > 0;
        }
        _last = frame;
        var now = frame.ServerNow;
        if (frame.Source != MonitoringSource.Live)
        {
            if (!_initialized) return;
            _recovering.Clear();
            foreach (var issue in _active.Values.Concat(_issues.Values).Where(x => x.Status != "Stav neověřen").ToArray())
                Put(issue with { Status = "Stav neověřen" }, issue, false);
            if (frame.Source == MonitoringSource.Synchronizing) return;
            var offline = frame.Source == MonitoringSource.Offline;
            if (_connection == null)
            {
                _lostAt = now;
                Put(new(Guid.NewGuid(), NotificationKind.Connection,
                    offline ? NotificationSeverity.Error : NotificationSeverity.Warning, now,
                    offline ? "Spojení přerušeno" : "Opožděný monitoring", "Orchestrator  ·  Čekám na aktuální data.",
                    "Aktivní", true, true));
            }
            else if (offline && !_connection.Error)
                Put(_connection with { Title = "Spojení přerušeno", Severity = NotificationSeverity.Error,
                    Changed = now, Unread = true }, _connection);
            return;
        }
        if (_connection != null)
        {
            var seconds = Math.Max(0, (long)(now - _lostAt).TotalSeconds);
            Put(_connection with { Active = false, Severity = NotificationSeverity.Resolved, Changed = now,
                Title = "Monitoring obnoven", Context = $"Orchestrator  ·  Výpadek trval {seconds} s.", Status = "Vyřešeno" }, _connection);
        }

        // A removed target cannot be confirmed healthy or safely opened by ID.
        foreach (var id in _active.Keys.Where(id => !frame.Services.ContainsKey(id)).ToArray())
        {
            _recovering.Remove(id);
            _active.Remove(id);
        }
        _dirty |= _entries.RemoveAll(x => x.Kind == NotificationKind.Service && !frame.Services.ContainsKey(x.ServiceId)) > 0;
        if (rows != null)
        {
            ObserveIssues(frame, rows);
            foreach (var row in rows) ObserveService(frame, frame.Services[row.Id], row);
        }
        else
        {
            foreach (var service in frame.Services.Values) ObserveService(frame, service, null);
        }
        _initialized = true;
    }

    // Keep timeout and disconnect as successive severities of one connectivity episode.
    // Other issues have independent lifetimes, even on the same service.
    private void ObserveIssues(MonitoringFrame frame, IReadOnlyList<ServiceRowViewModel> rows)
    {
        var seen = new HashSet<(uint, ServiceProblem)>();
        foreach (var row in rows)
        {
            foreach (var issue in row.Issues.Reverse())
            {
                var problem = issue.Problem;
                if (problem.Code is ServiceIssueCode.Disconnected or ServiceIssueCode.Timeout) continue;
                var key = (row.Id, problem);
                seen.Add(key);
                var previous = _issues.GetValueOrDefault(key);
                var entry = new NotificationEntry(previous?.Id ?? Guid.NewGuid(), NotificationKind.Service,
                    problem.Priority <= 3 ? NotificationSeverity.Error : NotificationSeverity.Warning,
                    previous?.Changed ?? frame.ServerNow, $"{row.Name} · {issue.Title}", $"{row.ShortGroup}  ·  {issue.Next}",
                    "Aktivní", true, previous?.Unread ?? _initialized, row.Id)
                    { Problem = problem, Acknowledged = previous?.Acknowledged == true, Dependencies = issue.Dependencies };
                Put(entry, previous, previous == null);
            }
        }
        foreach (var (key, entry) in _issues.ToArray())
        {
            if (seen.Contains(key)) continue;
            var (id, problem) = key;
            if (!frame.Services.TryGetValue(id, out var service))
            {
                _issues.Remove(key);
                continue;
            }
            // Missing telemetry, including a lost policy observation, is not evidence of recovery.
            var advice = frame.Advice.GetValueOrDefault(id);
            bool verified = problem.Code switch
            {
                ServiceIssueCode.AgentUnavailable => frame.AgentFor(service) is
                    { Link: AgentLink.Live, Process: not AgentProcess.Unknown },
                ServiceIssueCode.AgentStopped => frame.AgentFor(service) is
                    { Link: AgentLink.Live, Process: AgentProcess.Running },
                ServiceIssueCode.RestartNotSaved => service.RestartPersisted == true,
                ServiceIssueCode.RegistrationMissing => problem.RelatedServiceId is { } target &&
                    frame.Services.TryGetValue(target, out var world) &&
                    MapRegistration.Read(frame, service, world).State == CheckState.Satisfied,
                ServiceIssueCode.PlayerMismatch => rows.Any(r => r.Id == id && r.CountsVerified),
                ServiceIssueCode.ContainerStopped or ServiceIssueCode.ProcessStopped => service.StatusCode == 4,
                ServiceIssueCode.ConnectedWhileStopped => service.StatusCode == 4 || service.LinkState == "Disconnected",
                _ => advice != null && advice.Reason is not (PolicyReason.Stale or PolicyReason.InProgress or
                    PolicyReason.Maintenance or PolicyReason.Cooldown or PolicyReason.DependencyUnknown) &&
                    !advice.Checks.Any(c => c.TargetId == problem.RelatedServiceId && c.State == CheckState.Unknown)
            };
            if (!verified) Put(entry with { Status = "Stav neověřen" }, entry, false);
            else Put(entry with { Severity = NotificationSeverity.Resolved, Changed = frame.ServerNow, Active = false,
                Context = $"{frame.Groups.GetValueOrDefault(service.GroupId)}  ·  Problém již netrvá.", Status = "Vyřešeno" }, entry);
        }
    }

    private void ObserveService(MonitoringFrame frame, Service service, ServiceRowViewModel? row)
    {
        var id = service.Id;
        var previous = _active.GetValueOrDefault(id);
        var health = row?.Health ?? ServiceHealthEvaluator.Evaluate(frame, service);
        var group = frame.Groups.GetValueOrDefault(service.GroupId, $"Skupina {service.GroupId}");
        var now = frame.ServerNow;
        var problems = row?.Issues.Select(issue => issue.Problem) ?? ServiceIssueEvaluator.Evaluate(frame, service, health);
        if (problems.Any(p => p.Code is ServiceIssueCode.Timeout or ServiceIssueCode.Disconnected))
        {
            _recovering.Remove(id);
            bool error = health.Response == ServiceResponse.Disconnected;
            var severity = error ? NotificationSeverity.Error : NotificationSeverity.Warning;
            var changed = previous == null || previous.Severity != severity;
            if (!changed && previous!.Status == "Aktivní") return;
            var context = error
                ? health.Process == ServiceStatus.Running ? "Proces běží, spojení je přerušené." : "Spojení je přerušené."
                : frame.Samples.TryGetValue(id, out var sample) && sample.LinkGeneration == service.LinkGeneration &&
                  (service.ConnectedAtUtc == null || sample.ReceivedAt >= service.ConnectedAtUtc)
                    ? $"Poslední odpověď v {ServiceRowViewModel.Time(sample.ReceivedAt, now)}."
                    : "Bez odpovědi déle než 60 s.";
            Put(new(previous?.Id ?? Guid.NewGuid(), NotificationKind.Service, severity,
                changed ? now : previous!.Changed, service.Name + (error ? " · odpojeno" : " neodpovídá"),
                $"{group}  ·  {context}", "Aktivní", true,
                previous == null ? _initialized : previous.Unread || error && !previous.Error, id)
                { Acknowledged = !changed && previous?.Acknowledged == true }, previous, changed);
            return;
        }
        if (previous == null) return;
        if (health.Response != ServiceResponse.Healthy || health.Process is not (ServiceStatus.Running or ServiceStatus.Unmanaged))
        {
            _recovering.Remove(id);
            Put(previous with { Status = "Stav neověřen" }, previous, false);
            return;
        }
        // The global sample sequence also advances when only other services reply.
        var time = frame.Samples[id].ReceivedAt;
        if (!_recovering.TryGetValue(id, out var first) || first.Link != service.LinkGeneration)
        {
            _recovering[id] = (service.LinkGeneration, time);
            Put(previous with { Status = "Ověřuji obnovení" }, previous, false);
        }
        else if (time > first.Time)
        {
            _recovering.Remove(id);
            Put(previous with { Severity = NotificationSeverity.Resolved, Changed = now, Active = false,
                Title = $"{service.Name} opět odpovídá", Context = $"{group}  ·  Spojení ověřeno.", Status = "Vyřešeno" }, previous);
        }
    }

    // Only IDs registered at submission or restored from the personal journal can create a result.
    internal void Track(NotificationKind kind, Guid id) => _pending.Add((kind, id));

    internal void Result(NotificationKind kind, Guid id, string state, string context, DateTimeOffset now,
        bool restartFailed = false)
    {
        if (state == "Accepted") return;
        var previous = _entries.FirstOrDefault(x => x.Kind == kind && x.OperationId == id);
        if (!_pending.Remove((kind, id)) && previous == null) return;
        bool success = state is "Sent" or "Applied" or "Ready" or "Stopped" or "ProcessOnly";
        if (success && previous == null) return;
        var title = state switch
        {
            "Partial" when restartFailed => "Nastavení restartu se neuložilo",
            "Partial" => "Operace proběhla jen částečně",
            "Rejected" => "Operace byla odmítnuta",
            "Unknown" or "Unverified" => "Výsledek se nepodařilo ověřit",
            "ReviewRequired" => "Zásah vyžaduje kontrolu",
            "Verifying" => "Ověření zásahu trvá déle",
            "ReadinessUnknown" => "Provoz služby se nepodařilo ověřit",
            "Degraded" => "Omezený provoz po zásahu",
            "Ready" => "Provoz služby byl ověřen",
            "ProcessOnly" => "Proces běží bez kontroly odezvy",
            "Stopped" => "Zastavení služby bylo ověřeno",
            "Sent" or "Applied" => "Výsledek potvrzen",
            _ => "Operace se nezdařila"
        };
        var severity = success ? NotificationSeverity.Resolved :
            state is "Partial" or "Unknown" or "Unverified" or "Degraded" or "ReadinessUnknown" or "Verifying" ? NotificationSeverity.Warning : NotificationSeverity.Error;
        if (previous?.Title == title && previous.Status == HistoryRow.Describe(state)) return;
        Put(new(previous?.Id ?? Guid.NewGuid(), kind, severity, now, title, context,
            HistoryRow.Describe(state), state == "ReviewRequired", previous == null || previous.Unread ||
            !success && previous.Status == HistoryRow.Describe("Verifying") || severity == NotificationSeverity.Error &&
            !previous.Error, OperationId: id), previous);
        Publish();
    }
}
