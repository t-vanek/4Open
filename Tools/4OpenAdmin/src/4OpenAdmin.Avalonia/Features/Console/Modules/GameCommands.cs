using FourOpen.Admin.Client;

namespace FourOpen.Admin.Desktop;

public sealed partial class Workspace
{
    internal static CommandDefinition[] GameCommands() =>
    [
        new("players", CommandCategory.Population, "Online players by world and map", c =>
        {
            c.Owner.TerminalPlayers(c.Context.Snapshot.Frame.Source == MonitoringSource.Live);
            return Task.CompletedTask;
        }) { Keywords = "population users", Related = ["services", "monitor"] }
    ];
}
