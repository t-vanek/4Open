using System.Globalization;
using System.Text.RegularExpressions;

namespace FourOpen.Admin.Desktop;

internal sealed record TerminalCommand(string Verb, string Argument)
{
    internal static readonly Dictionary<string, (string Usage, string Description)> Commands = new()
    {
        ["monitor"] = ("[infrastructure | services | maps | service] [--group name] [--interval 5s] [--problems] [--compact] [--sort players] [--history 15m|1h]", "Live view · F8 pause/resume · Esc exit"),
        ["overview"] = ("", "Instance, system and service snapshot"),
        ["infrastructure"] = ("", "System metrics as seen by the agent"),
        ["cpu"] = ("", "CPU utilization and available processors"),
        ["memory"] = ("", "Used and total physical memory"),
        ["disk"] = ("", "Space on the agent volume"),
        ["network"] = ("", "Receive and send rates"),
        ["uptime"] = ("", "System uptime"),
        ["latency"] = ("[--sort asc|desc]", "Service response times"),
        ["connections"] = ("[--sort asc|desc]", "Service connections and sessions"),
        ["dependencies"] = ("[service] [--group name]", "Dependency checks for visible services"),
        ["registrations"] = ("", "Map registrations with Worlds"),
        ["issues"] = ("[--critical]", "Services requiring attention"),
        ["restarts"] = ("[--failed | --pending] [--since 1h] [--last n]", "Recent restart operations in this session"),
        ["status"] = ("[target] [--group name]", "Instance or target status"),
        ["services"] = ("", "Available services and command targets"),
        ["players"] = ("", "Online players by world and map"),
        ["health"] = ("[target] [--group name]", "Readiness and diagnostics"),
        ["check"] = ("patch", "Request a Patch process check through Orchestrator"),
        ["start"] = ("<service> [--group name]", "Preview starting a service"),
        ["stop"] = ("<service> [--group name]", "Preview stopping a service"),
        ["restart"] = ("<service> [--group name]", "Preview restarting a service"),
        ["confirm"] = ("<code>", "Approve a preview with its eight-character code"),
        ["cancel"] = ("", "Discard the current preview"),
        ["operations"] = ("[id] | [--pending | --failed] [--last n]", "Recent service operations in this session"),
        ["verify"] = ("[id]", "Fetch a result without repeating the action"),
        ["log"] = ("[target] [--group name] [--level warn|error] [--last n] [--since 10m|1h] [--find \"text\"]", "Filter session events. Use log alone to reset."),
        ["clear"] = ("", "Hide earlier lines. Use log to restore them."),
        ["history"] = ("", "Recent commands without confirmation codes"),
        ["help"] = ("[command]", "Command reference and examples")
    };

    internal string? Group { get; private set; }
    internal string? Level { get; private set; }
    internal string? Find { get; private set; }
    internal string? State { get; private set; }
    internal string? Sort { get; private set; }
    internal bool Problems { get; private set; }
    internal bool Critical { get; private set; }
    internal bool Compact { get; private set; }
    internal TimeSpan? Interval { get; private set; }
    internal TimeSpan? History { get; private set; }
    internal bool ServiceList => Verb == "monitor" && Argument is "" or "services" or "maps";
    internal int? Last { get; private set; }
    internal TimeSpan? Since { get; private set; }
    internal static bool InfrastructureCommand(string verb) =>
        verb is "infrastructure" or "cpu" or "memory" or "disk" or "network" or "uptime";
    internal bool MonitorList => Verb == "monitor" && Argument is "maps" or "services" or "infrastructure";
    internal bool Component => Argument is "agent" or "orchestrator";
    internal bool ChangesService => Verb is "start" or "stop" or "restart";
    internal string Action => char.ToUpperInvariant(Verb[0]) + Verb[1..];

    private static bool Positive(string value, out int number) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number > 0;

    // Quotes delimit a complete option value. There is no shell expansion or command chaining.
    internal static TerminalCommand? Parse(string input, out string error)
    {
        error = "Enter one command per line, up to 160 characters.";
        if (input.Length > 160 || input.Any(char.IsControl)) return null;
        var line = input.Trim();
        var verb = line.Split(' ', 2)[0].ToLowerInvariant();
        error = "Unknown command. Type help.";
        if (!Commands.TryGetValue(verb, out var help)) return null;
        error = $"Usage: {verb} {help.Usage}".TrimEnd();
        var tokens = Regex.Matches(line, """\G *("[^"]+"|[^" ]+)(?= |$)""");
        if (tokens.Count == 0 || tokens[^1].Index + tokens[^1].Length != line.Length) return null;
        var args = tokens.Skip(1).Select(m => m.Groups[1].Value).ToArray();
        int i = 0;
        while (i < args.Length && !args[i].StartsWith("--", StringComparison.Ordinal)) i++;
        var arg = string.Join(' ', args.Take(i)).ToLowerInvariant();
        var cmd = new TerminalCommand(verb, arg);
        bool filter = verb is "status" or "health" or "log" or "monitor" or "dependencies";
        if (verb == "check" && arg != "patch" ||
            verb == "help" && arg != "" && !Commands.ContainsKey(arg) ||
            verb == "confirm" && (arg.Length != 8 || !arg.All(Uri.IsHexDigit)) ||
            verb is "verify" or "operations" && i > 1 ||
            verb is "cancel" or "clear" or "history" or "services" or "players" && i != 0 ||
            (InfrastructureCommand(verb) || verb is "overview" or "latency" or "connections" or "registrations" or "issues" or "restarts") && i != 0 ||
            verb is "monitor" or "dependencies" && cmd.Component ||
            cmd.ChangesService && (arg == "" || cmd.Component)) return null;

        var seen = new HashSet<string>();
        while (i < args.Length)
        {
            var key = args[i++].ToLowerInvariant();
            if (!seen.Add(key)) return null;
            if (key == "--problems" && cmd.ServiceList) { cmd.Problems = true; continue; }
            if (key == "--compact" && verb == "monitor") { cmd.Compact = true; continue; }
            if (key == "--critical" && verb == "issues") { cmd.Critical = true; continue; }
            if (verb is "operations" or "restarts" && arg == "" && key is "--pending" or "--failed" && cmd.State == null)
            {
                cmd.State = key[2..];
                continue;
            }
            if (i == args.Length || args[i].StartsWith("--", StringComparison.Ordinal)) return null;
            var value = args[i++].Trim('"');
            if (string.IsNullOrWhiteSpace(value)) return null;
            switch (key)
            {
                case "--group" when (filter || cmd.ChangesService) && (arg != "" || verb == "monitor") && !cmd.Component && arg != "infrastructure":
                    cmd.Group = value;
                    break;
                case "--last" when verb == "log" || verb is "operations" or "restarts" && arg == "":
                    if (!Positive(value, out var n)) return null;
                    cmd.Last = n;
                    break;
                case "--level" when verb == "log":
                    cmd.Level = value.ToLowerInvariant();
                    if (cmd.Level is not ("warn" or "error")) return null;
                    break;
                case "--find" when verb == "log":
                    cmd.Find = value;
                    break;
                case "--interval" when verb == "monitor":
                    if (char.ToLowerInvariant(value[^1]) != 's' || !Positive(value[..^1], out var seconds) || seconds > 60) return null;
                    cmd.Interval = TimeSpan.FromSeconds(seconds);
                    break;
                case "--sort" when cmd.ServiceList || verb is "latency" or "connections":
                    cmd.Sort = value.ToLowerInvariant();
                    if (cmd.ServiceList ? cmd.Sort != "players" : cmd.Sort is not ("asc" or "desc")) return null;
                    break;
                case "--history" when verb == "monitor" && arg is not ("services" or "maps"):
                case "--since" when verb is "log" or "restarts":
                    if (!Positive(value[..^1], out var duration) || duration > 87600) return null;
                    var span = char.ToLowerInvariant(value[^1]) switch
                    {
                        'm' => TimeSpan.FromMinutes(duration), 'h' => TimeSpan.FromHours(duration), _ => TimeSpan.Zero
                    };
                    if (span == TimeSpan.Zero) return null;
                    if (key == "--history")
                    {
                        if (span > TimeSpan.FromHours(1)) return null;
                        cmd.History = span;
                    }
                    else cmd.Since = span;
                    break;
                default: return null;
            }
        }
        if (cmd.History != null && (cmd.Compact || arg == "" && (cmd.Group != null || cmd.Sort != null || cmd.Problems)))
            return null;
        return cmd;
    }

    internal static string GroupName(ConsoleService item) =>
        item.Target.Group == 0 ? "Global" : item.Row.ServiceGroup;

    internal static string ServiceName(ConsoleService item)
    {
        var row = item.Row;
        return row.IsWorld ? "world" : row.IsMap ? "map" : row.IsRelay ? "relay" :
            row.IsLogin ? "login" : row.IsPatch ? "patch" : row.IsLog ? "tlog" : "";
    }

    internal static string Address(ConsoleService item)
    {
        var name = ServiceName(item);
        return name is "world" or "map" or "relay" ? $"{name} {item.Target.Number:00}" : name;
    }

    internal bool MatchesGroup(ConsoleService item) =>
        Group == null || string.Equals(Group, GroupName(item), StringComparison.OrdinalIgnoreCase) ||
        Group == item.Target.Group.ToString(CultureInfo.InvariantCulture);

    internal bool Matches(ConsoleService item)
    {
        if (!MatchesGroup(item)) return false;
        var parts = Argument.Split(' ');
        if (parts[0] != ServiceName(item) || parts[0] == "") return false;
        return parts.Length == 1 ? parts[0] is "login" or "patch" or "tlog" :
            parts.Length == 2 && byte.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
            number == item.Target.Number;
    }
}
