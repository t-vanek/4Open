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

    private static readonly string[] HelpLines =
    [
        "MONITORING    status    services    players    health    check",
        "LIVE          monitor    overview    infrastructure",
        "SYSTEM        cpu    memory    disk    network    uptime",
        "SERVICES      latency    connections    dependencies    registrations    issues    restarts",
        "CONTROL       start     stop        restart    confirm   cancel",
        "OPERATIONS    operations    verify",
        "TERMINAL      log       clear       history    help",
        "help <command> for usage · Tab / Shift+Tab cycle · ↑↓ history · Ctrl+R recall",
        "F8 pause/resume · Ctrl+F search · F1 help · Esc close/cancel",
        "Ctrl+Shift+E copy/export options · Ctrl+L clear"
    ];

    public string QuickHelpText => string.Join(Environment.NewLine, HelpLines);

    private void TerminalHelp(string verb)
    {
        if (verb == "")
        {
            for (int i = 0; i < HelpLines.Length; i++)
                Output.Answer(HelpLines[i], i < 7 ? "TEXT" : "NOTE");
            return;
        }
        var (usage, description) = TerminalCommand.Commands[verb];
        Output.Answer($"{verb} {usage}".TrimEnd(), "NOTE");
        Output.Answer(description);
        if (verb is "status" or "health" or "log") Output.Answer("target   orchestrator | agent | service");
        if (verb is "status" or "health" or "log" or "monitor" or "dependencies" or "start" or "stop" or "restart")
        {
            Output.Answer("service  world 01 | map 02 | login | patch | tlog  ·  type services for available targets");
            Output.Answer($"{verb} world 01 --group lapiris", "NOTE");
        }
        if (verb is "start" or "stop" or "restart")
            Output.Answer("Review the impact, then use confirm <code> or cancel.");
        if (verb == "monitor")
            Output.Answer("monitor · monitor infrastructure · monitor services · monitor maps --group lapiris", "NOTE");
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
        var frame = session.ReadMonitoring();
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
                    if (TerminalCommand.InfrastructureCommand(name) && !TerminalMonitor.CanMeasure(session) ||
                        name is "confirm" or "cancel" || name == "check" && !(Agents.CanRequest && Live) ||
                        name is "operations" or "verify" && !CanReadServices && !Agents.Supported ||
                        name is "start" or "stop" or "restart" && !Output.Services.Any(s => Available(s, name, session, frame))) continue;
                    yield return name;
                }
                yield break;
            }
            if (verb == "monitor")
            {
                if (TerminalMonitor.CanMeasure(session)) yield return "monitor infrastructure";
                yield return "monitor services";
                yield return "monitor maps";
            }
            if (verb == "help")
                foreach (var name in TerminalCommand.Commands.Keys) yield return "help " + name;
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
            if (verb == "operations" && parsed.Argument == "" && (CanReadServices || Agents.Supported))
            {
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
