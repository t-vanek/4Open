using static FourOpen.Admin.Desktop.CommandCategory;
using static FourOpen.Admin.Desktop.CommandOption;

namespace FourOpen.Admin.Desktop;

public sealed partial class Workspace
{
    internal static CommandDefinition[] MonitoringCommands() =>
    [
        new("monitor", CommandCategory.Live, "Live view · F8 pause/resume · Esc exit", OpenView, CommandArgument.Monitor)
        {
            Options = [Group, Interval, Problems, Compact, CommandOption.Players, CommandOption.History],
            Examples = ["monitor services --problems", "monitor maps --group lapiris --sort players",
                "monitor map 02 --history 1h", "monitor infrastructure --history 15m"],
            Keywords = "dashboard live graph map world", Related = ["overview", "issues", "health"]
        },
        new("overview", CommandCategory.Live, "Instance, system and service snapshot", OpenView)
            { Related = ["monitor", "services"] },
        SystemMetric("infrastructure", "System metrics as seen by the agent", "host machine"),
        SystemMetric("cpu", "CPU utilization and available processors", "load"),
        SystemMetric("memory", "Used and total physical memory", "ram"),
        SystemMetric("disk", "Space on the agent volume", "storage filesystem"),
        SystemMetric("network", "Receive and send rates", "throughput rx tx"),
        SystemMetric("uptime", "System uptime", "host runtime"),
        new("status", CommandCategory.Services, "Instance or target status", ShowStatus, CommandArgument.Target)
            { Options = [Group], Examples = ["status", "status map 02 --group lapiris"], Related = ["health", "services"] },
        new("services", CommandCategory.Services, "Available services and command targets", c =>
        {
            c.Owner.TerminalServices();
            return Task.CompletedTask;
        }) { Keywords = "world map login patch tlog", Related = ["status", "health"] },
        new("health", CommandCategory.Services, "Readiness and diagnostics", ShowStatus, CommandArgument.Target)
            { Options = [Group], Examples = ["health", "health world 01"], Related = ["issues", "dependencies"] },
        new("check", CommandCategory.Services, "Request a Patch process check through Orchestrator",
            c => c.Owner.CheckPatch(c.Context.Session), CommandArgument.Patch, CommandAccess.Probe)
            { Examples = ["check patch"], Related = ["operations", "verify"] },
        new("latency", Diagnostics, "Service response times", ServiceReport)
            { Options = [Sort], Examples = ["latency --sort desc"], Keywords = "ping", Related = ["connections"] },
        new("connections", Diagnostics, "Service connections and sessions", ServiceReport)
            { Options = [Sort], Examples = ["connections --sort asc"], Related = ["latency"] },
        new("dependencies", Diagnostics, "Dependency checks for visible services", ServiceReport, CommandArgument.Service)
            { Options = [Group], Examples = ["dependencies world 01"], Related = ["health", "registrations"] },
        new("registrations", Diagnostics, "Map registrations with Worlds", ServiceReport)
            { Related = ["health", "dependencies"] },
        new("issues", Diagnostics, "Services requiring attention", ServiceReport)
            { Options = [Critical], Examples = ["issues --critical"], Keywords = "problems errors", Related = ["health"] }
    ];

    private static CommandDefinition SystemMetric(string name, string description, string keywords) =>
        new(name, CommandCategory.Infrastructure, description, OpenView, Access: CommandAccess.Measure)
            { Keywords = keywords, Related = ["monitor", "overview"] };

    private static Task OpenView(CommandCall c) =>
        c.Output.OpenMonitor(c.Context.Session, c.Command, c.Item, c.Context.Snapshot,
            () => c.Owner.ReadTerminal(c.Context.Session));

    private static Task ShowStatus(CommandCall c)
    {
        c.Owner.TerminalStatus(c.Context.Session, c.Command, c.Item, c.Context.Snapshot.Frame);
        return Task.CompletedTask;
    }

    private static Task ServiceReport(CommandCall c)
    {
        c.Output.ServiceReport(c.Command, c.Item, c.Context.Snapshot);
        return Task.CompletedTask;
    }
}
