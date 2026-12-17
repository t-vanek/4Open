using CommunityToolkit.Mvvm.ComponentModel;
using FourOpen.Admin.Client;

namespace FourOpen.Admin.Desktop;

public sealed partial class OperationsConsole
{
    [ObservableProperty] private bool confirming;
    [ObservableProperty] private string connectionLabel = "", readySummary = "", resumeLabel = "Resume";
    [ObservableProperty] private bool reconnecting;
    private DateTimeOffset? _lastLive;
    [ObservableProperty] private string countdown = "";
    internal string PlayersOnline { get; private set; } = "—";
    private long _clearedThrough;
    private readonly List<string> _history = [];
    private int _position;
    private string _draft = "";
    [ObservableProperty] private string input = "", completion = "", started = "";
    [ObservableProperty] private bool showIntro, hasWarnings;
    [ObservableProperty] private string serviceSummary = "", playerSummary = "", warningSummary = "";

    private void UpdateSummary(MonitoringFrame frame)
    {
        Reconnecting = frame.Source == MonitoringSource.Offline;
        ConnectionLabel = frame.Source switch
        {
            MonitoringSource.Live => "● Connected",
            MonitoringSource.Delayed => "● Delayed",
            MonitoringSource.Synchronizing => "● Synchronizing",
            _ => "● Reconnecting"
        };
        if (frame.Source == MonitoringSource.Live)
        {
            _lastLive = frame.CapturedAt;
            var population = InstancePopulation.Read(frame, Services.Where(s => s.Row.IsWorld).Select(s => s.Row.GroupId));
            PlayersOnline = population.Total?.ToString() ?? "—";
        }
        else PlayersOnline = "—";
        PlayerSummary = $"Players {PlayersOnline}";
        UpdateWarnings();
    }

    private void UpdateWarnings()
    {
        foreach (var world in Services.Where(s => s.Row.IsWorld))
            world.AffectedMap = Services.FirstOrDefault(m => m.Missing && m.Target.Group == world.Target.Group) is { } map
                ? TerminalCommand.Address(map) : null;
        var live = _source == MonitoringSource.Live;
        var ready = $"{Services.Count(s => s.Status == "READY")}/{Services.Length}";
        ServiceSummary = live ? $"{ready} ready" : "Services —";
        ReadySummary = live ? $"Ready {ready}" : "Ready —";
        var count = live ? Services.Count(s => s.NeedsAttention) : 0;
        HasWarnings = count > 0;
        WarningSummary = HasWarnings ? $"{count} affected · health" :
            !live && _lastLive is { } seen ? $"Last data {seen.ToLocalTime():HH:mm:ss}" : "";
    }

    internal void ShowHistory()
    {
        if (_history.Count == 0) Answer("No recent commands.");
        for (int i = 0; i < _history.Count; i++) Answer($"{i + 1,2}  {_history[i]}");
    }

    private void ResetInput()
    {
        EndCompletion();
        _beforeCompletion = "";
        _history.Clear();
        _position = 0;
        Input = _draft = Completion = "";
    }

    private string[] _matches = [];
    private int _matchIndex;
    private bool _cycling;
    private string? _reverseQuery;

    partial void OnInputChanged(string value)
    {
        if (!_cycling) EndCompletion();
    }

    private void EndCompletion()
    {
        _beforeCompletion = "";
        Completion = "";
        _matches = [];
        _reverseQuery = null;
    }

    internal bool DismissCompletion()
    {
        if (_reverseQuery == null && _matches.Length == 0) return false;
        Input = _beforeCompletion;
        EndCompletion();
        return true;
    }

    private string _beforeCompletion = "";

    internal void SearchHistory()
    {
        if (_reverseQuery == null)
        {
            _reverseQuery = _beforeCompletion = Input;
            _matches = _history.AsEnumerable().Reverse().Where(x => x.Contains(Input, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            _matchIndex = -1;
        }
        Cycle(1);
    }

    private void Cycle(int direction)
    {
        if (_matches.Length == 0)
        {
            Completion = _reverseQuery == null ? "No match · F1 help" : "No matching command · Esc to return";
            return;
        }
        _matchIndex = (_matchIndex + direction + _matches.Length) % _matches.Length;
        _cycling = true;
        try { Input = _matches[_matchIndex]; }
        finally { _cycling = false; }
        var keys = _reverseQuery == null ? "Tab / Shift+Tab" : $"Ctrl+R · {_reverseQuery}";
        Completion = _matches.Length == 1 && _reverseQuery == null ? "" :
            $"{keys}  {_matchIndex + 1}/{_matches.Length}  ·  Esc to return";
    }

    internal void Recall(int direction)
    {
        if (_position == _history.Count) _draft = Input;
        _position = Math.Clamp(_position + direction, 0, _history.Count);
        Input = _position == _history.Count ? _draft : _history[_position];
    }

    private string Address(ServiceRowViewModel row) =>
        Services.Any(s => s.Row != row && string.Equals(s.Row.Name, row.Name, StringComparison.OrdinalIgnoreCase))
            ? $"{row.ServiceGroup} / {row.Name}" : row.Name;

    internal string CompletionInput => _matches.Length > 0 && _reverseQuery == null ? _beforeCompletion : Input;

    internal void Complete(IEnumerable<string> options, int direction)
    {
        var original = CompletionInput;
        var prefix = original.TrimStart();
        var matches = options.Where(s => s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && s != prefix)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (_matches.Length == 0 || _reverseQuery != null || !_matches.SequenceEqual(matches))
        {
            EndCompletion();
            Input = original;
            _beforeCompletion = original;
            _matches = matches;
            _matchIndex = direction > 0 ? -1 : 0;
        }
        Cycle(direction);
    }

    internal void BeginInput()
    {
        CloseMonitor();
        EndCompletion();
        if (Paused) TogglePause();
        Search = Input = Completion = _draft = "";
        _position = _history.Count;
    }

    internal void Echo(string prompt, string command, bool remember = true)
    {
        if (remember && _history.LastOrDefault() != command)
        {
            if (_history.Count >= 50) _history.RemoveAt(0);
            _history.Add(command);
            _position = _history.Count;
        }
        Write("COMMAND", command, prompt: prompt);
        UpdateCount();
    }

    internal void Answer(string text, string kind = "TEXT", string? highlight = null)
    {
        var prefix = kind switch
        {
            "OK" or "WARN" or "ERROR" or "PREVIEW" or "CANCEL" => $"[{kind}] ",
            "HINT" => "[INFO] ", "PENDING" => "[WAIT] ", _ => ""
        };
        Write(kind, prefix + text, attention: kind is "WARN" or "ERROR" or "DEGRADED", highlight: highlight);
        UpdateCount();
    }

    internal void ClearScreen()
    {
        _clearedThrough = _sequence;
        Refresh();
    }

    private TerminalCommand? _log;

    internal void ResetFilter() => ShowLog(null, false);

    internal void ShowLog(ConsoleService? item, bool warnings, TerminalCommand? query = null)
    {
        _filterStart = _sequence;
        LogService = item;
        ProblemsOnly = warnings;
        _log = query is { Component: true } or { Level: "error" } or { Find: not null } or
            { Since: not null } or { Last: not null } ? query : null;
        if (query != null) _clearedThrough = 0;
        OnPropertyChanged(nameof(HasFilter));
        OnPropertyChanged(nameof(Heading));
        Refresh();
    }

    internal void LogResult()
    {
        int visible = Events.Count(e => !e.Response && !e.Prompt);
        int stored = _lines.Count(e => !e.Response && !e.Prompt);
        var live = _source == MonitoringSource.Live ? "LIVE" : "OFFLINE";
        Answer(visible == 0 ? $"No matching events · {stored} stored · {live} · Reset with log" :
            $"{visible} matching events · {stored} stored · {live}", "HINT");
    }

    private void InitialStatus()
    {
        foreach (var group in Services.GroupBy(s => s.Row.GroupId))
        {
            Write("GROUP", $"{TerminalCommand.GroupName(group.First())}  ·  {_time.ToLocalTime():HH:mm:ss}");
            var last = group.Last();
            foreach (var item in group)
            {
                var count = item.Row.ShowPlayers ? $"   {item.Row.Players} players" : "";
                var text = $"{(item == last ? "└─" : "├─")} {item.Row.Name,-11} {item.Status,-9}{count}";
                Write(item.Status == "READY" ? "HEALTHY" : "SERVICE", text, item.Target.Id, item.NeedsAttention);
            }
        }
    }
}
