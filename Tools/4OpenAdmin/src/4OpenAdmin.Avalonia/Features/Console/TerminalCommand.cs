using System.Globalization;
using System.Text.RegularExpressions;

namespace FourOpen.Admin.Desktop;

internal sealed record TerminalCommand(CommandDefinition Definition, string Argument)
{
    internal static IReadOnlyDictionary<string, CommandDefinition> Commands => CommandRegistry.Default.Commands;
    internal string Verb => Definition.Name;
    internal string? HelpOption { get; private set; }
    internal string? HelpValue { get; private set; }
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
    internal bool MonitorList => Verb == "monitor" && Argument is "maps" or "services" or "infrastructure";
    internal bool Component => Argument is "agent" or "orchestrator";
    internal bool TakesTarget => Definition.TakesService && Argument != "" && !Component && !MonitorList;
    internal bool ChangesService => Definition.RequiresConfirmation;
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
        var registry = CommandRegistry.Default;
        if (registry.Find(verb) is not { } definition) return null;
        error = $"Usage: {definition.Usage()}";
        var tokens = Regex.Matches(line, """\G *("[^"]+"|[^" ]+)(?= |$)""");
        if (tokens.Count == 0 || tokens[^1].Index + tokens[^1].Length != line.Length) return null;
        var args = tokens.Skip(1).Select(m => m.Groups[1].Value).ToArray();
        int i = 0;
        while (i < args.Length && !args[i].StartsWith("--", StringComparison.Ordinal)) i++;
        var arg = string.Join(' ', args.Take(i)).ToLowerInvariant();
        var cmd = new TerminalCommand(definition, arg);
        if (verb == definition.Alias)
        {
            error = $"Usage: {verb}";
            return args.Length == 0 ? cmd with { HelpOption = "compact" } : null;
        }
        if (definition.Argument == CommandArgument.Help)
        {
            if (i != 0) return args.Length == 1 && registry.Find(arg) != null ? cmd : null;
            if (args.Length == 0) return cmd;
            var option = args[0].ToLowerInvariant();
            if (!definition.Options.Any(o => o.Key == option)) return null;
            if (option is "--all" or "--sections" or "--categories")
                return args.Length == 1 ? cmd with { HelpOption = option } : null;
            if (args.Length != 2 || args[1].StartsWith("--", StringComparison.Ordinal)) return null;
            var text = args[1].Trim('"').Trim();
            return text.Length == 0 ? null : cmd with { HelpOption = option, HelpValue = text };
        }
        bool valid = definition.Argument switch
        {
            CommandArgument.None => i == 0,
            CommandArgument.Patch => arg == "patch",
            CommandArgument.Code => arg.Length == 8 && arg.All(Uri.IsHexDigit),
            CommandArgument.Operation => i <= 1,
            CommandArgument.Service or CommandArgument.Monitor => !cmd.Component,
            CommandArgument.RequiredService => arg != "" && !cmd.Component,
            CommandArgument.Target => true,
            _ => false
        };
        if (!valid) return null;

        var seen = new HashSet<string>();
        while (i < args.Length)
        {
            var key = args[i++].ToLowerInvariant();
            var option = definition.Options.FirstOrDefault(o => o.Key == key);
            if (option == null || !seen.Add(option.ExclusiveGroup ?? key)) return null;
            if (key == "--problems" && cmd.ServiceList) { cmd.Problems = true; continue; }
            if (key == "--compact") { cmd.Compact = true; continue; }
            if (key == "--critical") { cmd.Critical = true; continue; }
            if (arg == "" && key is "--pending" or "--failed")
            {
                cmd.State = key[2..];
                continue;
            }
            if (i == args.Length || args[i].StartsWith("--", StringComparison.Ordinal)) return null;
            var value = args[i++].Trim('"');
            if (string.IsNullOrWhiteSpace(value)) return null;
            switch (key)
            {
                case "--group" when (arg != "" || verb == "monitor") && !cmd.Component && arg != "infrastructure":
                    cmd.Group = value;
                    break;
                case "--last" when verb == "log" || arg == "":
                    if (!Positive(value, out var n)) return null;
                    cmd.Last = n;
                    break;
                case "--level":
                    cmd.Level = value.ToLowerInvariant();
                    if (cmd.Level is not ("warn" or "error")) return null;
                    break;
                case "--find":
                    cmd.Find = value;
                    break;
                case "--interval":
                    if (char.ToLowerInvariant(value[^1]) != 's' || !Positive(value[..^1], out var seconds) || seconds > 60) return null;
                    cmd.Interval = TimeSpan.FromSeconds(seconds);
                    break;
                case "--sort" when cmd.ServiceList || verb is "latency" or "connections":
                    cmd.Sort = value.ToLowerInvariant();
                    if (cmd.ServiceList ? cmd.Sort != "players" : cmd.Sort is not ("asc" or "desc")) return null;
                    break;
                case "--history" when verb == "monitor" && arg is not ("services" or "maps"):
                case "--since":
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
