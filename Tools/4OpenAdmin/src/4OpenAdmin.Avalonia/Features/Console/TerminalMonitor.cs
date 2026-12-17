using CommunityToolkit.Mvvm.ComponentModel;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;
using Microsoft.AspNetCore.SignalR;
using ServiceSample = FourOpen.Orchestrator.Contracts.V2.ServiceSample;

namespace FourOpen.Admin.Desktop;

public sealed record MonitorLine(string Text, string Kind = "TEXT")
{
    public bool Heading => Kind == "NOTE";
    public bool Ready => Kind == "READY";
    public bool Warning => Kind == "DEGRADED";
    public bool Failed => Kind == "ERROR";
}

// One read at a time, scoped to a command and a connection generation.
internal sealed class TerminalMonitor(TerminalCommand command, ServiceTarget? target) : IDisposable
{
    internal TerminalCommand Command => command;
    internal ServiceTarget? Target => target;
    internal bool Live => command.Verb == "monitor";
    internal bool SystemView => !Live || command.Argument == "infrastructure" ||
        command.Argument == "" && command.Group == null && !command.Problems && command.Sort == null;
    private DateTimeOffset _nextRender;
    private MonitoringSource? _shownSource;
    private bool _showingSample;
    private (ServiceTarget Target, string Status, string Registration, bool Fresh)[] _shownStates = [];

    // Rate-limit numeric changes only. Never keep a lost connection, an expired measurement
    // or an unavailable service on screen as live until the next display interval.
    internal bool ShouldRender(MonitoringFrame frame, ConsoleService[] services)
    {
        if (command.Interval is not { } interval) return true;
        var sample = _reading?.Current(frame.ServerNow);
        var current = sample != null;
        var states = services.Select(s => (s.Target, s.Status, s.RegistrationState, s.Row.Good)).ToArray();
        if (frame.ServerNow < _nextRender && _shownSource == frame.Source &&
            _showingSample == current && _shownStates.SequenceEqual(states)) return false;
        _nextRender = frame.ServerNow + interval;
        if (sample != null && sample.ExpiresAtUtc < _nextRender) _nextRender = sample.ExpiresAtUtc;
        _shownSource = frame.Source;
        _showingSample = current;
        _shownStates = states;
        return true;
    }

    internal void Resume() => _nextRender = default;

    private SessionContext _context;
    private CancellationTokenSource? _request;
    private InfrastructureOverview? _reading;
    private DateTimeOffset _next;
    private bool _failed;

    internal static bool CanMeasure(IDesktopAdminSession session) =>
        session.Permissions.Contains("services.read") && session.Permissions.Contains("agents.read") &&
        RealmPanel.CanRead(session, 0) && session is IInfrastructureReader { SupportsInfrastructure: true };

    public void Dispose()
    {
        var request = _request;
        _request = null;
        request?.Cancel();
        request?.Dispose();
        _reading = null;
        _next = _nextRender = default;
        _failed = false;
    }

    internal async Task Read(IDesktopAdminSession session, TerminalMonitoringSnapshot snapshot, TerminalSystemHistory history)
    {
        var frame = snapshot.Frame;
        var context = SessionContext.From(frame);
        if (_context != context) Dispose();
        _context = context;
        if (!context.DataIsFresh || !snapshot.CanMeasure || _request != null || frame.ServerNow < _next) return;
        _next = frame.ServerNow.AddSeconds(2);
        var request = _request = new CancellationTokenSource();
        try
        {
            var result = await ((IInfrastructureReader)session).GetInfrastructureAsync(request.Token);
            if (_request != request || !context.IsCurrent(session)) return;
            var latest = TerminalMonitoringSnapshot.Capture(session, session.ReadMonitoring());
            if (latest.Scope != snapshot.Scope || context != SessionContext.From(latest.Frame)) return;
            _reading = result;
            if (result.Current(latest.Frame.ServerNow) is { } sample)
                history.Observe(result.Agent.NodeId, sample);
            _failed = false;
        }
        catch (Exception ex) when (ex is ControlException or OperationCanceledException or IOException
            or InvalidOperationException or InvalidDataException or HubException
            or System.Net.WebSockets.WebSocketException or TimeoutException)
        {
            if (_request != request) return;
            _reading = null;
            _nextRender = default;
            _failed = true;
        }
        finally
        {
            if (_request == request)
            {
                _request = null;
                request.Dispose();
            }
        }
    }

    internal IEnumerable<MonitorLine> SystemLines(TerminalMonitoringSnapshot snapshot)
    {
        var frame = snapshot.Frame;
        if (!snapshot.CanMeasure)
        {
            yield return new("Infrastructure unavailable. Requires agent access, group 0 and server support.", "DEGRADED");
            yield break;
        }
        if (_context != SessionContext.From(frame) || _reading?.Current(frame.ServerNow) is not { } sample)
        {
            yield return new(_failed ? "Could not read infrastructure." :
                _request != null ? "Reading infrastructure…" : "No fresh infrastructure sample.", "DEGRADED");
            yield break;
        }

        bool AllOr(string name) => command.Verb is "monitor" or "overview" or "infrastructure" || command.Verb == name;
        yield return new($"SYSTEM  ·  {_reading.Agent.NodeName}  ·  {sample.Platform} {sample.SystemVersion} {sample.Architecture}" +
            (sample.InContainer ? "  ·  Agent in container" : "") + $"  ·  {sample.MeasuredAtUtc.ToLocalTime():HH:mm:ss}", "NOTE");
        if (command.Compact)
        {
            var cpu = sample.CpuPercent is { } percent ? $"{percent:0.#}%" : "—";
            yield return new($"CPU {cpu}   RX {Rate(sample.ReceiveBytesPerSecond)}   TX {Rate(sample.SendBytesPerSecond)}");
            yield return new("RAM        " + Usage(sample.TotalMemoryBytes, sample.AvailableMemoryBytes));
            yield break;
        }
        if (AllOr("cpu")) yield return new($"CPU        {Meter(sample.CpuPercent)}   {sample.AvailableProcessors} logical processors available");
        if (AllOr("memory")) yield return new("Memory     " + Usage(sample.TotalMemoryBytes, sample.AvailableMemoryBytes));
        if (AllOr("disk")) yield return new("Volume     " + Usage(sample.VolumeBytes, sample.FreeVolumeBytes));
        if (AllOr("network")) yield return new($"Network    RX {Rate(sample.ReceiveBytesPerSecond)}    TX {Rate(sample.SendBytesPerSecond)}");
        if (AllOr("uptime"))
        {
            var seconds = sample.UptimeSeconds;
            yield return new($"Uptime     {seconds / 86400}d {seconds / 3600 % 24:00}h {seconds / 60 % 60:00}m {seconds % 60:00}s");
        }
    }

    private static string Meter(double? percent)
    {
        if (percent is not (>= 0 and <= 100)) return "—";
        var bars = (int)Math.Round(percent.Value / 5);
        return new string('█', bars) + new string('░', 20 - bars) + $" {percent,5:0.0}%";
    }

    private static string Usage(long? total, long? free) =>
        total is > 0 && free is >= 0 && free <= total
            ? Meter(100d * (total - free) / total) + $"   {(total - free) / 1073741824d:0.0} / {total / 1073741824d:0.0} GiB used"
            : "—";

    private static string Rate(long? bytes) => bytes switch
    {
        null or < 0 => "—", < 1024 => $"{bytes} B/s", < 1048576 => $"{bytes / 1024d:0.0} KiB/s",
        _ => $"{bytes / 1048576d:0.00} MiB/s"
    };
}

public sealed partial class OperationsConsole
{
    private readonly TerminalSystemHistory _systemHistory = new();
    private TerminalMonitor? _monitor;
    partial void OnMonitoringChanged(bool value) => UpdateCount();
    [ObservableProperty] private bool monitoring;
    [ObservableProperty] private MonitorLine[] monitorLines = [];

    internal void CloseMonitor()
    {
        if (_monitor == null) return;
        _monitor.Dispose();
        _monitor = null;
        Monitoring = false;
        MonitorLines = [];
    }

    internal async Task OpenMonitor(IDesktopAdminSession session, TerminalCommand command, ConsoleService? item,
        TerminalMonitoringSnapshot snapshot, Func<TerminalMonitoringSnapshot> refresh)
    {
        var view = _monitor = new TerminalMonitor(command, item?.Target);
        if (view.Live)
        {
            SelectedEvent = null;
            Monitoring = true;
            RefreshMonitor(session, snapshot);
            return;
        }
        await view.Read(session, snapshot, _systemHistory);
        if (_monitor != view) return;
        if (session.Completion.IsCompleted) { Reset(); return; }
        // Rebuild visible rows after the await. A group can disappear without a reconnect.
        var current = refresh();
        if (_monitor != view) return;
        if (current.CanRead && current.Scope == snapshot.Scope &&
            SessionContext.From(snapshot.Frame).IsCurrent(session))
        {
            foreach (var line in Report(view, current)) Answer(line.Text, line.Kind);
        }
        else Answer("No live monitoring data.", "WARN");
        CloseMonitor();
    }

    internal void RefreshMonitor(IDesktopAdminSession session, TerminalMonitoringSnapshot snapshot)
    {
        if (_monitor is not { Live: true } view) return;
        if (view.SystemView) _ = view.Read(session, snapshot, _systemHistory);
        if (Paused && MonitorLines.Length > 0) return;
        if (!view.ShouldRender(snapshot.Frame, Services)) return;
        var lines = Report(view, snapshot).ToArray();
        if (!MonitorLines.SequenceEqual(lines)) MonitorLines = lines;
    }

    private IEnumerable<MonitorLine> Report(TerminalMonitor view, TerminalMonitoringSnapshot snapshot)
    {
        var frame = snapshot.Frame;
        if (frame.Source != MonitoringSource.Live)
        {
            var last = _lastLive is { } seen ? $" Last data {seen.ToLocalTime():HH:mm:ss}." : "";
            yield return new($"Monitoring {frame.Source} · waiting for live data.{last}", "DEGRADED");
            yield break;
        }
        var cmd = view.Command;
        if (view.SystemView)
        {
            foreach (var line in view.SystemLines(snapshot)) yield return line;
            if (cmd.History is { } period && snapshot.CanMeasure)
                foreach (var line in _systemHistory.Lines(frame.ServerNow, period)) yield return line;
        }
        if (TerminalCommand.InfrastructureCommand(cmd.Verb) || cmd.Argument == "infrastructure") yield break;
        if (view.Target is { } target)
        {
            var item = Services.FirstOrDefault(x => x.Target == target);
            if (item == null || !target.Matches(frame))
                yield return new("Service no longer available. Type services.", "DEGRADED");
            else
                foreach (var line in Detail(item, frame.ServerNow, cmd)) yield return line;
            yield break;
        }

        var rows = Services.Where(s => (cmd.Argument != "maps" || s.Row.IsMap) && cmd.MatchesGroup(s)).ToArray();
        if (rows.Length == 0) { yield return new("No matching services.", "DEGRADED"); yield break; }
        if (cmd.Problems) rows = rows.Where(s => s.Status != "READY").ToArray();
        if (rows.Length == 0) { yield return new("No current service issues.", "READY"); yield break; }
        if (cmd.Sort == "players")
            rows = rows.OrderByDescending(s => s.Row.ShowPlayers ? CurrentSample(s)?.Users : null).ToArray();
        if (cmd.Compact)
        {
            foreach (var s in rows)
            {
                var sample = CurrentSample(s);
                var players = s.Row.ShowPlayers ? $"  Players {sample?.Users.ToString() ?? "—"}" : "";
                yield return new($"{Label(s)} {s.Status,-10} {Ping(sample),9}{players}  {s.Explanation}".TrimEnd(), Tone(s));
            }
            yield break;
        }
        yield return new($"SERVICES  ·  {rows.Count(x => x.Status == "READY")}/{rows.Length} ready  ·  {frame.ServerNow.ToLocalTime():HH:mm:ss}", "NOTE");
        yield return new($"{"SERVICE",-13} {"GROUP",-16} {"STATUS",-10} {"PING",9} {"PLAYERS",9} {"SESSIONS",10}", "NOTE");
        foreach (var s in rows)
        {
            var sample = CurrentSample(s);
            var players = s.Row.ShowPlayers ? sample?.Users.ToString() : null;
            var sessions = s.Row.IsLog ? null : sample?.Sessions.ToString();
            yield return new($"{Label(s)} {s.Status,-10} {Ping(sample),9} {players ?? "—",9} {sessions ?? "—",10}", Tone(s));
            if (s.Explanation != "") yield return new("  └─ " + s.Explanation, Tone(s));
        }
    }

    private static string Label(ConsoleService s) => $"{TerminalCommand.Address(s),-13} {TerminalCommand.GroupName(s),-16}";
    private static string Tone(ConsoleService s) => s.Status switch
    {
        "READY" => "READY", "FAILED" => "ERROR", _ => "DEGRADED"
    };
    private static ServiceSample? CurrentSample(ConsoleService s) =>
        s.Live && s.Row.Good && s.StoppedAt == null && s.Row.Health.Process != ServiceStatus.Stopped ? s.Row.Last : null;
    private static string Ping(ServiceSample? sample) => sample == null ? "—" : $"{sample.PingMs} ms";

    private static IEnumerable<MonitorLine> Detail(ConsoleService s, DateTimeOffset now, TerminalCommand cmd)
    {
        var sample = CurrentSample(s);
        yield return new($"{Label(s)} {s.Status}  {s.Explanation}".TrimEnd(), Tone(s));
        if (cmd.Compact)
        {
            var activity = s.Row.IsLog ? $"Accepted {sample?.Log?.Accepted.ToString() ?? "—"}" :
                s.Row.ShowPlayers ? $"Players {sample?.Users.ToString() ?? "—"}" : $"Sessions {sample?.Sessions.ToString() ?? "—"}";
            yield return new($"Latency {Ping(sample)}  ·  {activity}");
            yield break;
        }
        yield return new($"Process       {(s.StoppedAt != null ? "Stopped" : s.Row.Health.Process)}");
        yield return new($"Connection    {(s.StoppedAt != null ? "Unknown" : s.Row.Health.Response)}");
        if (s.Row.IsMap) yield return new($"Registration  {s.RegistrationState}");
        if (s.Row.ShowPlayers) yield return new($"Players       {sample?.Users.ToString() ?? "—"}    Peak {sample?.PeakUsers.ToString() ?? "—"}");
        if (s.Row.IsLog) yield return new($"Messages      Accepted {sample?.Log?.Accepted.ToString() ?? "—"}    Rejected {sample?.Log?.Rejected.ToString() ?? "—"}");
        else yield return new($"Sessions      {sample?.Sessions.ToString() ?? "—"}");
        yield return new($"Latency       {Ping(sample)}");
        yield return new($"Sample        {sample?.ReceivedAt.ToLocalTime().ToString("HH:mm:ss") ?? "—"}");
        foreach (var line in TerminalCharts.Service(s.Row, now, cmd.History ?? TimeSpan.FromMinutes(15)))
            yield return line;
    }

    internal void ServiceReport(TerminalCommand cmd, ConsoleService? selected, TerminalMonitoringSnapshot snapshot)
    {
        var verb = cmd.Verb;
        if (snapshot.Frame.Source != MonitoringSource.Live)
        {
            Answer($"No live service measurements. Monitoring {snapshot.Frame.Source}.", "WARN");
            return;
        }
        var rows = Services.Where(s => (selected == null || s == selected) &&
            (verb != "registrations" || s.Row.IsMap) && (verb != "issues" || s.Status != "READY") &&
            (!cmd.Critical || s.Status == "FAILED" || s.Status == "STOPPED" && !s.Row.InMaintenance)).ToArray();
        if (cmd.Sort != null)
        {
            uint? Key(ConsoleService s) => verb == "latency" ? CurrentSample(s)?.PingMs :
                s.Row.IsLog ? null : CurrentSample(s)?.Sessions;
            var ordered = rows.OrderBy(s => Key(s) == null);
            rows = (cmd.Sort == "desc" ? ordered.ThenByDescending(Key) : ordered.ThenBy(Key)).ToArray();
        }
        if (rows.Length == 0)
        {
            Answer(verb == "issues" && Services.Length != 0 ?
                (cmd.Critical ? "No critical service issues." : "No current service issues.") : "No matching services.", "HINT");
            return;
        }
        foreach (var s in rows)
        {
            var sample = CurrentSample(s);
            var label = Label(s);
            switch (verb)
            {
                case "latency": Answer($"{label} {Ping(sample),9}  {s.Status}", Tone(s)); break;
                case "connections":
                    Answer($"{label} {(s.StoppedAt != null ? "Unknown" : s.Row.Health.Response),-14} Sessions {(s.Row.IsLog ? null : sample?.Sessions.ToString()) ?? "—"}", Tone(s));
                    break;
                case "issues": Answer($"{label} {s.Status}  {s.Explanation}", Tone(s)); break;
                case "registrations":
                    Answer($"{label} {s.RegistrationState}", s.Missing ? "DEGRADED" : "TEXT");
                    break;
                case "dependencies":
                    if (s.Row.Advice?.Checks is not { Length: > 0 } checks)
                    {
                        Answer($"{label} {(s.Row.Advice == null ? "No dependency data" : "No dependencies")}", "NOTE");
                        break;
                    }
                    foreach (var check in checks)
                    {
                        var target = Services.FirstOrDefault(x => x.Target.Id == check.TargetId);
                        var name = target == null ? "unavailable" : Label(target).TrimEnd();
                        Answer($"{label} {check.Kind} {name} · {check.State}",
                            check.State is CheckState.Satisfied or CheckState.Informational ? "TEXT" : "DEGRADED");
                    }
                    break;
            }
        }
    }
}
