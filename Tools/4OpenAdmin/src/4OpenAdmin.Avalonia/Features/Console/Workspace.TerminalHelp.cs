using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

public sealed partial class Workspace
{
    private string ServiceAddress(ConsoleService item, bool includeGroup = false)
    {
        var address = TerminalCommand.Address(item);
        if (address == "") return "—";
        var same = Output.Services.Where(s => TerminalCommand.Address(s) == address).ToArray();
        if (same.Length == 1 && !includeGroup) return address;
        var group = TerminalCommand.GroupName(item);
        if (same.Count(s => string.Equals(TerminalCommand.GroupName(s), group, StringComparison.OrdinalIgnoreCase)) > 1 ||
            group.Contains('"')) group = item.Target.Group.ToString();
        return address + " --group " + (group.Contains(' ') ? $"\"{group}\"" : group);
    }

    private static readonly (string Title, string Commands)[] HelpGroups =
    [
        ("MONITORING", "status services players health check"),
        ("LIVE", "monitor overview infrastructure"),
        ("SYSTEM", "cpu memory disk network uptime"),
        ("SERVICES", "latency connections dependencies registrations issues restarts"),
        ("CONTROL", "start stop restart confirm cancel"),
        ("OPERATIONS", "operations verify"),
        ("TERMINAL", "log clear history help")
    ];

    private static readonly string[] KeyHelp =
    [
        "help <command> for usage · Tab / Shift+Tab cycle · ↑↓ history · Ctrl+R recall",
        "F8 pause/resume · Ctrl+F search · F1 help · Esc close/cancel",
        "Ctrl+Shift+E copy/export options · Ctrl+L clear"
    ];

    private static bool CanReadProbes(IDesktopAdminSession session) =>
        session is IAgentDiagnostics { SupportsAgentDiagnostics: true } && CanReadAgent(session) &&
        RealmPanel.CanRead(session, 0) && (session as IServiceManagement)?.AllowsServiceGroup(0) != false;

    private bool CommandAvailable(string verb, IDesktopAdminSession session, TerminalMonitoringSnapshot snapshot) =>
        snapshot.CanRead && verb switch
        {
            "confirm" or "cancel" => TerminalCode != null,
            "check" => CanReadProbes(session) && Agents.CanRequest && snapshot.Frame.Source == MonitoringSource.Live,
            "restarts" => snapshot.CanReadHistory,
            "operations" or "verify" => snapshot.CanReadHistory || CanReadProbes(session),
            "start" or "stop" or "restart" => Output.Services.Any(s => Available(s, verb, session, snapshot.Frame)),
            _ => !TerminalCommand.InfrastructureCommand(verb) || snapshot.CanMeasure
        };

    public string QuickHelpText { get; private set; } = "";

    private void RefreshTerminalHelp(IDesktopAdminSession session, TerminalMonitoringSnapshot snapshot)
    {
        var lines = new List<string>();
        foreach (var group in HelpGroups)
        {
            var commands = group.Commands.Split(' ').Where(name => CommandAvailable(name, session, snapshot));
            var text = string.Join("    ", commands);
            if (text.Length != 0) lines.Add($"{group.Title,-14}{text}");
        }
        var help = string.Join(Environment.NewLine, lines.Concat(KeyHelp));
        if (QuickHelpText == help) return;
        QuickHelpText = help;
        OnPropertyChanged(nameof(QuickHelpText));
    }

    private void TerminalHelp(string verb, IDesktopAdminSession session, TerminalMonitoringSnapshot snapshot)
    {
        if (verb == "")
        {
            RefreshTerminalHelp(session, snapshot);
            foreach (var line in QuickHelpText.Split(Environment.NewLine))
                Output.Answer(line, KeyHelp.Contains(line) ? "NOTE" : "TEXT");
            return;
        }
        if (!CommandAvailable(verb, session, snapshot))
        {
            Output.Answer("Command unavailable for this session.", "HINT");
            return;
        }
        var (usage, description) = TerminalCommand.Commands[verb];
        if (verb == "monitor" && !snapshot.CanMeasure) usage = usage.Replace("infrastructure | ", "");
        Output.Answer($"{verb} {usage}".TrimEnd(), "NOTE");
        Output.Answer(description);
        if (verb is "status" or "health" or "log") Output.Answer(CanReadAgent(session) ? "target   orchestrator | agent | service" : "target   orchestrator | service");
        if (verb is "status" or "health" or "log" or "monitor" or "dependencies" or "start" or "stop" or "restart")
        {
            Output.Answer("service  world 01 | map 02 | login | patch | tlog  ·  type services for available targets");
            Output.Answer($"{verb} world 01 --group lapiris", "NOTE");
        }
        if (verb is "start" or "stop" or "restart")
            Output.Answer("Review the impact, then use confirm <code> or cancel.");
        if (verb == "monitor")
        {
            Output.Answer("monitor services --problems · monitor maps --group lapiris --sort players", "NOTE");
            Output.Answer("monitor map 02 --history 1h · --interval 1s to 60s · --compact", "NOTE");
            if (snapshot.CanMeasure) Output.Answer("monitor infrastructure --history 15m", "NOTE");
        }
        if (verb == "log")
        {
            Output.Answer("log map 02 --level warn --last 50 --since 10m --find \"registration\"", "NOTE");
            Output.Answer("warn includes errors. Use minutes (m) or hours (h).");
        }
        if (verb == "operations") Output.Answer("--failed includes degraded, unverified and failed results.");
        if (verb is "operations" or "verify")
            Output.Answer("Use a full ID or eight unique leading characters from operations.");
    }

    private bool Available(ConsoleService item, string verb, IDesktopAdminSession session, MonitoringFrame frame)
    {
        if (verb is not ("start" or "stop" or "restart")) return true;
        if (!CanReadServices || !item.Target.Matches(frame) || History.Any(h => h.ServiceAction && h.Pending)) return false;
        var service = frame.Services[item.Target.Id];
        var driver = ServiceBinding.Resolve(service).Driver;
        if (service.Automation?.Hold == "ReviewRequired" ||
            driver == ServiceDriver.Agent && verb != "stop" && WorldStopped(frame, ParentWorld(item.Row))) return false;
        if (verb == "start") return ActionReason(session, frame, service, "services.start", "Start") == "";
        return ActionReason(session, frame, service, "services.stop", "Stop") == "" &&
            (verb == "stop" || driver is ServiceDriver.Agent or ServiceDriver.Docker &&
                ActionReason(session, frame, service, "services.start", "Restart") == "");
    }

    internal void CompleteTerminal(int direction = 1)
    {
        if (_session is not { } session) return;
        var snapshot = ReadTerminal(session);
        if (!snapshot.CanRead) return;
        var frame = snapshot.Frame;
        IEnumerable<string> Choices()
        {
            if (TerminalCode != null)
            {
                yield return "cancel";
                yield return "confirm ";
                yield break;
            }
            var input = Output.Input.TrimStart();
            var verb = input.Split(' ')[0].ToLowerInvariant();
            if (!input.Contains(' '))
            {
                foreach (var name in TerminalCommand.Commands.Keys)
                {
                    if (CommandAvailable(name, session, snapshot)) yield return name;
                }
                yield break;
            }
            if (!CommandAvailable(verb, session, snapshot)) yield break;
            if (verb == "monitor")
            {
                if (snapshot.CanMeasure) yield return "monitor infrastructure";
                yield return "monitor services";
                yield return "monitor maps";
            }
            if (verb == "help")
                foreach (var name in TerminalCommand.Commands.Keys)
                    if (CommandAvailable(name, session, snapshot)) yield return "help " + name;
            if (verb == "check" && Agents.CanRequest && Live) yield return "check patch";
            if (verb is "status" or "health" or "log")
            {
                yield return verb + " orchestrator";
                if (CanReadAgent(session)) yield return verb + " agent";
            }
            if (verb is "status" or "health" or "log" or "monitor" or "dependencies" or "start" or "stop" or "restart")
                foreach (var s in Output.Services.Where(s => TerminalCommand.ServiceName(s) != "" && Available(s, verb, session, frame)))
                {
                    var address = verb + " " + TerminalCommand.Address(s);
                    yield return verb + " " + ServiceAddress(s, input.StartsWith(address + " -", StringComparison.OrdinalIgnoreCase));
                }
            var prefix = input[..(input.LastIndexOf(' ') + 1)];
            if (verb == "log" && prefix.EndsWith("--level ", StringComparison.OrdinalIgnoreCase))
            {
                yield return prefix + "warn";
                yield return prefix + "error";
                yield break;
            }
            if (TerminalCommand.Parse(prefix, out _) is not { } parsed) yield break;
            if (verb == "log")
            {
                if (parsed.Level == null)
                {
                    yield return prefix + "--level warn";
                    yield return prefix + "--level error";
                }
                if (parsed.Last == null) yield return prefix + "--last ";
                if (parsed.Since == null) yield return prefix + "--since ";
                if (parsed.Find == null) yield return prefix + "--find \"";
            }
            if (verb == "monitor")
            {
                if (parsed.Interval == null) yield return prefix + "--interval 5s";
                if (!parsed.Compact && parsed.History == null) yield return prefix + "--compact";
                if (parsed.History == null && !parsed.Compact && !parsed.Problems && parsed.Sort == null &&
                    (parsed.Group == null || parsed.Argument != "") && parsed.Argument is not ("maps" or "services"))
                    yield return prefix + "--history 1h";
                if (parsed.ServiceList && parsed.History == null)
                {
                    if (!parsed.Problems) yield return prefix + "--problems";
                    if (parsed.Sort == null) yield return prefix + "--sort players";
                    if (parsed.Group == null)
                        foreach (var group in Output.Services.Select(s => s.Target.Group).Distinct())
                            yield return prefix + "--group " + group;
                }
            }
            if (verb is "latency" or "connections" && parsed.Sort == null)
            {
                yield return prefix + "--sort desc";
                yield return prefix + "--sort asc";
            }
            if (verb == "issues" && !parsed.Critical) yield return prefix + "--critical";
            if (verb is "operations" or "restarts" && parsed.Argument == "")
            {
                if (verb == "restarts" && parsed.Since == null) yield return prefix + "--since 1h";
                if (parsed.State == null)
                {
                    yield return prefix + "--pending";
                    yield return prefix + "--failed";
                }
                if (parsed.Last == null) yield return prefix + "--last ";
            }
        }
        Output.Complete(Choices(), direction);
    }
}
