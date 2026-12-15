using FourOpen.Admin.Client;
using FourOpen.Control.Contracts.V2;

namespace FourOpen.Admin.Desktop;

public enum NotificationKind { Connection, Service, Operation, Announcement }
public enum NotificationSeverity { Warning, Error, Resolved }

public sealed record NotificationEntry(Guid Id, NotificationKind Kind, NotificationSeverity Severity,
    DateTimeOffset Changed, string Title, string Context, string Status, bool Active, bool Unread,
    uint ServiceId = 0, Guid OperationId = default)
{
    public string Time => Changed.ToLocalTime().ToString("HH:mm");
    public string AccessibleName => $"{(Unread ? "Nepřečtené" : "Přečtené")}. {Title}. {Context}. {Status}. {Time}";
    public bool Error => Severity == NotificationSeverity.Error;
    public bool Resolved => Severity == NotificationSeverity.Resolved;
    public bool Result => Kind is NotificationKind.Operation or NotificationKind.Announcement;
}

// One instance per workspace. All inputs are delivered on the same thread as Workspace.Tick.
internal sealed class NotificationCenter
{
    private readonly List<NotificationEntry> _entries = [];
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
            if (item.Active) _active[item.ServiceId] = item;
            else _active.Remove(item.ServiceId);
        }
        _dirty = true;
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
        _recovering.Clear();
        _dirty |= _entries.RemoveAll(x => !x.Result) > 0;
    }

    internal void Update(MonitoringFrame frame, bool monitor, bool operations, bool game)
    {
        bool Revoked(NotificationKind kind) => kind == NotificationKind.Operation ? !operations :
            kind == NotificationKind.Announcement && !game;
        if (!operations || !game)
        {
            _pending.RemoveWhere(x => Revoked(x.Kind));
            _dirty |= _entries.RemoveAll(x => Revoked(x.Kind)) > 0;
        }
        if (!monitor) ResetMonitoring();
        else Observe(frame);
        Publish();
    }

    private void Observe(MonitoringFrame frame)
    {
        if (_last is { } last)
        {
            if (frame.Generation < last.Generation) return;
            if (last.Cursor.ServerEpoch != frame.Cursor.ServerEpoch) ResetMonitoring();
            else if (frame.Generation == last.Generation &&
                (frame.Cursor.Sequence < last.Cursor.Sequence || frame.SampleSequence < last.SampleSequence)) return;
        }
        _last = frame;
        var now = frame.ServerNow;
        if (frame.Source != MonitoringSource.Live)
        {
            if (!_initialized) return;
            _recovering.Clear();
            foreach (var issue in _active.Values.Where(x => x.Status != "Stav neověřen").ToArray())
                Put(issue with { Status = "Stav neověřen" }, issue, false);
            if (frame.Source == MonitoringSource.Synchronizing) return;
            var offline = frame.Source == MonitoringSource.Offline;
            if (_connection == null)
            {
                _lostAt = now;
                Put(new(Guid.NewGuid(), NotificationKind.Connection,
                    offline ? NotificationSeverity.Error : NotificationSeverity.Warning, now,
                    offline ? "Spojení přerušeno" : "Opožděný monitoring", "TControl  ·  Čekám na aktuální data.",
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
                Title = "Monitoring obnoven", Context = $"TControl  ·  Výpadek trval {seconds} s.", Status = "Vyřešeno" }, _connection);
        }

        // A removed target cannot be confirmed healthy or safely opened by ID.
        foreach (var id in _active.Keys.Where(id => !frame.Services.ContainsKey(id)).ToArray())
        {
            _recovering.Remove(id);
            _active.Remove(id);
        }
        _dirty |= _entries.RemoveAll(x => x.Kind == NotificationKind.Service && !frame.Services.ContainsKey(x.ServiceId)) > 0;
        foreach (var service in frame.Services.Values) ObserveService(frame, service);
        _initialized = true;
    }

    private void ObserveService(MonitoringFrame frame, Service service)
    {
        var id = service.Id;
        var previous = _active.GetValueOrDefault(id);
        var health = ServiceHealthEvaluator.Evaluate(frame, service);
        var group = frame.Groups.GetValueOrDefault(service.GroupId, $"Skupina {service.GroupId}");
        var now = frame.ServerNow;
        if (health.Process is ServiceStatus.Running or ServiceStatus.Unmanaged &&
            health.Response is ServiceResponse.Timeout or ServiceResponse.Disconnected)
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
                previous == null ? _initialized : previous.Unread || error && !previous.Error, id), previous, changed);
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
        bool success = state is "Sent" or "Applied";
        if (success && previous == null) return;
        var title = state switch
        {
            "Partial" when restartFailed => "Nastavení restartu se neuložilo",
            "Partial" => "Operace proběhla jen částečně",
            "Rejected" => "Operace byla odmítnuta",
            "Unknown" or "Unverified" => "Výsledek se nepodařilo ověřit",
            "Sent" or "Applied" => "Výsledek potvrzen",
            _ => "Operace se nezdařila"
        };
        var severity = success ? NotificationSeverity.Resolved :
            state is "Partial" or "Unknown" or "Unverified" ? NotificationSeverity.Warning : NotificationSeverity.Error;
        if (previous?.Title == title && previous.Status == HistoryRow.Describe(state)) return;
        Put(new(previous?.Id ?? Guid.NewGuid(), kind, severity, now, title, context,
            HistoryRow.Describe(state), false, previous == null || previous.Unread || severity == NotificationSeverity.Error &&
            !previous.Error, OperationId: id), previous);
        Publish();
    }
}
