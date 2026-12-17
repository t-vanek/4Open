using FourOpen.Admin.Client;

namespace FourOpen.Admin.Desktop;

public sealed partial class Workspace
{
    public string QuickHelpText { get; private set; } = "";

    internal void RefreshQuickHelp()
    {
        if (_session is { } session) RefreshTerminalHelp(session, ReadTerminal(session));
    }

    private void RefreshTerminalHelp(IDesktopAdminSession session, TerminalMonitoringSnapshot snapshot)
    {
        var help = string.Join(Environment.NewLine, CompactHelp(new(this, session, snapshot)));
        if (QuickHelpText == help) return;
        QuickHelpText = help;
        OnPropertyChanged(nameof(QuickHelpText));
    }

    private IEnumerable<string> CompactHelp(CommandContext context)
    {
        var entries = VisibleCommands(context).Where(x => x.State == CommandAvailability.Available);
        foreach (var category in entries.GroupBy(x => x.Definition.Category))
        {
            var names = category.Select(x => x.Definition.Alias is { } alias
                ? $"{x.Definition.Name}   {alias}" : x.Definition.Name);
            yield return $"{category.Key.Name.ToUpperInvariant(),-17}{string.Join("   ", names)}";
        }
        if (!context.Snapshot.CanRead) yield break;
        yield return "help <command> for usage · help --all · Tab / Shift+Tab cycle · ↑↓ history · Ctrl+R recall";
        yield return "F8 pause/resume · Ctrl+F search · F1 help · Esc close/cancel · Ctrl+L clear";
        yield return "Ctrl+Shift+E copy/export options";
    }

    private void TerminalHelp(TerminalCommand cmd, CommandContext context)
    {
        if (cmd.HelpOption == "compact")
        {
            foreach (var line in CompactHelp(context)) Output.Answer(line);
            return;
        }

        var visible = VisibleCommands(context).ToArray();
        var sections = visible.GroupBy(x => x.Definition.Category.Section).ToArray();
        var categories = visible.GroupBy(x => x.Definition.Category).ToArray();
        bool Match(string name) => string.Equals(name, cmd.HelpValue, StringComparison.OrdinalIgnoreCase);
        void Title(string text) => Output.Answer(text.ToUpperInvariant(), "NOTE");
        void Missing() => Output.Answer("No matching commands in this session.", "HINT");
        void Row(CommandDefinition d, CommandAvailability state, bool path = false)
        {
            var detail = path ? $"{d.Category.Section.Name} / {d.Category.Name}" : d.Description;
            var disabled = state == CommandAvailability.Disabled;
            var suffix = disabled ? "  ·  " + DisabledReason(context) : "";
            Output.Answer($"  {d.Name,-16}{detail}{suffix}", disabled ? "DEGRADED" : "TEXT");
        }

        if (cmd.Argument != "")
        {
            var definition = CommandRegistry.Default.Find(cmd.Argument);
            var entry = visible.FirstOrDefault(x => x.Definition == definition);
            if (entry.Definition == null) { Missing(); return; }
            CommandDetail(entry.Definition, entry.State, context);
            return;
        }
        switch (cmd.HelpOption)
        {
            case null:
            case "--sections":
                Title("4Open Admin · Command sections");
                foreach (var section in sections)
                    Output.Answer($"  {section.Key.Name.ToUpperInvariant(),-16}{section.Key.Description}");
                if (cmd.HelpOption == null)
                {
                    Output.Answer("help --section monitoring   ·   help --category services   ·   help --categories", "NOTE");
                    Output.Answer("help <command>   ·   help --find map   ·   help --all   ·   commands for a short list", "NOTE");
                }
                return;
            case "--categories":
                foreach (var section in sections)
                    Output.Answer($"{section.Key.Name.ToUpperInvariant(),-16}" +
                        string.Join("   ", section.Select(x => x.Definition.Category.Name).Distinct()));
                return;
            case "--find":
                var matches = visible.Where(x => x.Definition.MatchesSearch(cmd.HelpValue!)).ToArray();
                if (matches.Length == 0) { Missing(); return; }
                Title("Search results · " + cmd.HelpValue);
                foreach (var (definition, state) in matches) Row(definition, state, true);
                return;
            case "--all":
            case "--section":
            case "--category":
                var found = false;
                foreach (var category in categories)
                {
                    var key = category.Key;
                    if (cmd.HelpOption == "--section" && !Match(key.Section.Name) ||
                        cmd.HelpOption == "--category" && !Match(key.Name)) continue;
                    found = true;
                    Title($"{key.Section.Name} / {key.Name}");
                    foreach (var (definition, state) in category) Row(definition, state);
                }
                if (!found) Missing();
                return;
        }
    }

    private static string DisabledReason(CommandContext context) => context.Snapshot.Frame.Source == MonitoringSource.Live
        ? "Unavailable · no eligible target" : $"Unavailable · {context.Snapshot.Frame.Source}";

    private void CommandDetail(CommandDefinition d, CommandAvailability state, CommandContext context)
    {
        var snapshot = context.Snapshot;
        Output.Answer($"{d.Name}  ·  {d.Category.Section.Name} / {d.Category.Name}".ToUpperInvariant(), "NOTE");
        Output.Answer(d.Description);
        if (state == CommandAvailability.Disabled) Output.Answer(DisabledReason(context), "WARN");
        Output.Answer("USAGE     " + d.Usage(snapshot.CanMeasure), "NOTE");
        if (d.Alias != null) Output.Answer($"  {d.Alias}   Compact list of available commands");
        if (d.Argument == CommandArgument.Target)
            Output.Answer(CanReadAgent(context.Session) ? "  target   orchestrator | agent | service" : "  target   orchestrator | service");
        if (d.TakesService) Output.Answer("  service  world 01 | map 02 | login | patch | tlog  ·  type services for targets");
        if (!d.Examples.IsEmpty)
        {
            Output.Answer("EXAMPLES", "NOTE");
            foreach (var line in d.Examples)
                if (snapshot.CanMeasure || !line.StartsWith("monitor infrastructure", StringComparison.Ordinal))
                    Output.Answer("  " + line);
        }
        if (!d.Options.IsEmpty)
        {
            Output.Answer("OPTIONS", "NOTE");
            foreach (var option in d.Options) Output.Answer($"  {option.Syntax,-21}{option.Description}");
            if (d.Options.Contains(CommandOption.Pending)) Output.Answer("  Select either --pending or --failed.");
        }
        if (d.RequiresConfirmation)
        {
            var permissions = d.Name switch
            {
                "start" => "services.start", "stop" => "services.stop", _ => "services.start and services.stop"
            };
            Output.Answer($"REQUIRES  {permissions} and access to the target", "NOTE");
            Output.Answer("Review the impact, then use confirm <code> or cancel.");
        }
        if (d.Argument == CommandArgument.Operation)
            Output.Answer("Use a full ID or eight unique leading characters from operations.");
        var related = d.Related.Where(name => Availability(TerminalCommand.Commands[name], context) ==
            CommandAvailability.Available).ToArray();
        if (related.Length != 0) Output.Answer("RELATED   " + string.Join("   ", related), "NOTE");
    }
}
