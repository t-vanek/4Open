using System.Collections.Frozen;
using System.Collections.Immutable;
using FourOpen.Admin.Client;

namespace FourOpen.Admin.Desktop;

internal sealed record CommandSection(string Name, string Description)
{
    internal static readonly CommandSection Instance = new("instance", "Instance information and access");
    internal static readonly CommandSection Monitoring = new("monitoring", "Infrastructure and service monitoring");
    internal static readonly CommandSection Management = new("management", "Service control and operations");
    internal static readonly CommandSection Game = new("game", "Game worlds and population");
    internal static readonly CommandSection Players = new("players", "Characters and player administration");
    internal static readonly CommandSection Security = new("security", "Operators, permissions and audit");
    internal static readonly CommandSection Terminal = new("terminal", "Help, event output and command history");

    internal static readonly ImmutableArray<CommandSection> All =
        [Instance, Monitoring, Management, Game, Players, Security, Terminal];
}

internal sealed record CommandCategory(CommandSection Section, string Name)
{
    internal static readonly CommandCategory Live = new(CommandSection.Monitoring, "live");
    internal static readonly CommandCategory Infrastructure = new(CommandSection.Monitoring, "infrastructure");
    internal static readonly CommandCategory Services = new(CommandSection.Monitoring, "services");
    internal static readonly CommandCategory Diagnostics = new(CommandSection.Monitoring, "diagnostics");
    internal static readonly CommandCategory Control = new(CommandSection.Management, "control");
    internal static readonly CommandCategory Confirmation = new(CommandSection.Management, "confirmation");
    internal static readonly CommandCategory Operations = new(CommandSection.Management, "operations");
    internal static readonly CommandCategory Population = new(CommandSection.Game, "population");
    internal static readonly CommandCategory Help = new(CommandSection.Terminal, "help");
    internal static readonly CommandCategory Output = new(CommandSection.Terminal, "output");
    internal static readonly CommandCategory History = new(CommandSection.Terminal, "history");
}

internal enum CommandArgument { None, Target, Service, RequiredService, Monitor, Patch, Code, Operation, Help }
internal enum CommandAccess { Read, Measure, Probe, Control, Preview, History, Restarts }
internal enum CommandEcho { Normal, Forget, Custom }
internal enum CommandAvailability { Available, Disabled, Hidden }

internal readonly record struct CommandContext(Workspace Owner, IDesktopAdminSession Session, TerminalMonitoringSnapshot Snapshot);
internal sealed record CommandCall(CommandContext Context, TerminalCommand Command, string Input, ConsoleService? Item)
{
    internal Workspace Owner => Context.Owner;
    internal OperationsConsole Output => Owner.Output;
    internal void Echo(bool remember = true) => Output.Echo(Owner.Prompt, Input, remember);
}

internal sealed record CommandDefinition(string Name, CommandCategory Category, string Description,
    Func<CommandCall, Task> Execute, CommandArgument Argument = CommandArgument.None, CommandAccess Access = CommandAccess.Read)
{
    internal ImmutableArray<CommandOption> Options { get; init; } = [];
    internal ImmutableArray<string> Examples { get; init; } = [];
    internal ImmutableArray<string> Related { get; init; } = [];
    internal string Keywords { get; init; } = "";
    internal CommandEcho Echo { get; init; }
    internal string? Alias { get; init; }
    internal bool RequiresConfirmation => Access == CommandAccess.Control;
    internal bool TakesService => Argument is CommandArgument.Target or CommandArgument.Service or
        CommandArgument.RequiredService or CommandArgument.Monitor;

    internal bool MatchesSearch(string text) =>
        Name.Contains(text, StringComparison.OrdinalIgnoreCase) ||
        Alias?.Contains(text, StringComparison.OrdinalIgnoreCase) == true ||
        Description.Contains(text, StringComparison.OrdinalIgnoreCase) ||
        Keywords.Contains(text, StringComparison.OrdinalIgnoreCase);

    internal string Usage(bool canMeasure = true)
    {
        var arg = Argument switch
        {
            CommandArgument.Target => "[target]",
            CommandArgument.Service => "[service]",
            CommandArgument.RequiredService => "<service>",
            CommandArgument.Monitor => canMeasure ? "[infrastructure | services | maps | service]" : "[services | maps | service]",
            CommandArgument.Patch => "patch",
            CommandArgument.Code => "<code>",
            CommandArgument.Operation => Options.IsEmpty ? "[id]" : "[id] |",
            CommandArgument.Help => "[command | " + string.Join(" | ", Options.Select(o => o.Syntax)) + "]",
            _ => ""
        };
        var usage = arg.Length == 0 ? Name : $"{Name} {arg}";
        if (Argument == CommandArgument.Help || Options.IsEmpty) return usage;
        var options = Options.GroupBy(o => o.ExclusiveGroup ?? o.Key)
            .Select(g => "[" + string.Join(" | ", g.Select(o => o.Syntax)) + "]");
        return usage + " " + string.Join(" ", options);
    }
}

internal sealed class CommandRegistry
{
    internal static readonly CommandRegistry Default = new([
        .. Workspace.MonitoringCommands(), .. Workspace.ManagementCommands(),
        .. Workspace.GameCommands(), .. Workspace.TerminalCommands()
    ]);

    internal ImmutableArray<CommandDefinition> Entries { get; }
    internal FrozenDictionary<string, CommandDefinition> Commands { get; }
    private readonly FrozenDictionary<string, CommandDefinition> _lookup;

    internal CommandRegistry(IEnumerable<CommandDefinition> commands)
    {
        Entries = commands.ToImmutableArray();
        // Both lookup and display order come from the same modules. Aliases never add a second help entry.
        var names = Entries.ToDictionary(d => d.Name, StringComparer.OrdinalIgnoreCase);
        Commands = names.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        var categories = new Dictionary<string, CommandCategory>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in Entries)
        {
            if (d.Alias != null) names.Add(d.Alias, d);
            if (!CommandSection.All.Contains(d.Category.Section) ||
                !categories.TryAdd(d.Category.Name, d.Category) && categories[d.Category.Name] != d.Category)
                throw new ArgumentException($"Ambiguous command category {d.Category.Name}");
            if (d.Related.Any(name => !Commands.ContainsKey(name)))
                throw new ArgumentException($"Unknown related command for {d.Name}");
        }
        _lookup = names.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    internal CommandDefinition? Find(string name) => _lookup.GetValueOrDefault(name);
}
