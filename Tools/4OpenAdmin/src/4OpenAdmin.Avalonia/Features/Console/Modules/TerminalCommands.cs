namespace FourOpen.Admin.Desktop;

public sealed partial class Workspace
{
    internal static CommandDefinition[] TerminalCommands() =>
    [
        new("help", CommandCategory.Help, "Command reference and examples", c =>
        {
            c.Owner.TerminalHelp(c.Command, c.Context);
            return Task.CompletedTask;
        }, CommandArgument.Help)
        {
            Alias = "commands",
            Options = [CommandOption.All, CommandOption.Sections, CommandOption.Categories, CommandOption.Section,
                CommandOption.Category, CommandOption.Search],
            Examples = ["help --section monitoring", "help --category services", "help --find map", "help log"],
            Keywords = "commands reference shortcuts"
        },
        new("log", CommandCategory.Output, "Filter session events. Use log alone to reset.", c =>
        {
            c.Output.ShowLog(c.Item, c.Command.Level == "warn", c.Command);
            c.Echo();
            c.Output.LogResult();
            return Task.CompletedTask;
        }, CommandArgument.Target)
        {
            Echo = CommandEcho.Custom, Options = [CommandOption.Group, CommandOption.Level, CommandOption.Last, CommandOption.Since, CommandOption.Find],
            Examples = ["log", "log map 02 --level warn --last 50 --since 10m --find \"registration\""],
            Related = ["clear", "history"], Keywords = "events search"
        },
        new("clear", CommandCategory.Output, "Hide earlier lines. Use log to restore them.", c =>
        {
            c.Output.ClearScreen();
            return Task.CompletedTask;
        }) { Related = ["log"] },
        new("history", CommandCategory.History, "Recent commands without confirmation codes", c =>
        {
            c.Output.ShowHistory();
            return Task.CompletedTask;
        }) { Echo = CommandEcho.Forget, Related = ["log", "help"], Keywords = "recall" }
    ];
}
