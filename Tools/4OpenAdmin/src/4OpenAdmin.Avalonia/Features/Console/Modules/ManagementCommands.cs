using System.Collections.Immutable;

namespace FourOpen.Admin.Desktop;

public sealed partial class Workspace
{
    internal static CommandDefinition[] ManagementCommands() =>
    [
        ControlCommand("start", "Preview starting a service", ["stop", "restart", "operations"]),
        ControlCommand("stop", "Preview stopping a service", ["start", "restart", "operations"]),
        ControlCommand("restart", "Preview restarting a service", ["start", "stop", "operations", "verify"]),
        new("confirm", CommandCategory.Confirmation, "Approve a preview with its eight-character code",
            c => c.Owner.ConfirmPreview(c.Command.Argument), CommandArgument.Code, CommandAccess.Preview)
            { Echo = CommandEcho.Custom, Related = ["cancel"] },
        new("cancel", CommandCategory.Confirmation, "Discard the current preview", c =>
        {
            c.Owner.CancelService();
            c.Echo();
            c.Output.Answer("Preview cancelled. No action sent.", "CANCEL");
            return Task.CompletedTask;
        }, Access: CommandAccess.Preview) { Echo = CommandEcho.Custom, Related = ["confirm"] },
        new("operations", CommandCategory.Operations, "Recent operations in this session",
            ReadOperations, CommandArgument.Operation, CommandAccess.History)
        {
            Echo = CommandEcho.Custom, Options = [CommandOption.Pending, CommandOption.Failed, CommandOption.Last],
            Examples = ["operations --pending", "operations --failed --last 10"], Related = ["verify", "restarts"]
        },
        new("verify", CommandCategory.Operations, "Fetch a result without repeating the action",
            ReadOperations, CommandArgument.Operation, CommandAccess.History)
            { Echo = CommandEcho.Custom, Examples = ["verify", "verify ab12cd34"], Related = ["operations"] },
        new("restarts", CommandCategory.Operations, "Recent restart operations in this session",
            ReadOperations, Access: CommandAccess.Restarts)
        {
            Echo = CommandEcho.Custom, Options = [CommandOption.Failed, CommandOption.Pending, CommandOption.Since, CommandOption.Last],
            Examples = ["restarts --failed --last 10", "restarts --pending --since 1h"], Related = ["operations", "verify"]
        }
    ];

    private static CommandDefinition ControlCommand(string name, string description, ImmutableArray<string> related) =>
        new(name, CommandCategory.Control, description, c => c.Owner.PreviewTerminalAction(c.Item!, c.Command.Action),
            CommandArgument.RequiredService, CommandAccess.Control)
        {
            Options = [CommandOption.Group], Examples = [$"{name} login", $"{name} map 02", $"{name} world 01 --group lapiris"],
            Keywords = "process service", Related = related
        };

    private static Task ReadOperations(CommandCall c) =>
        c.Owner.TerminalHistory(c.Context.Session, c.Command, c.Input, c.Context.Snapshot);

    private string RetryPreview() => _review != null && Output.Selected != null
        ? $" Run {_review.Action.ToLowerInvariant()} {ServiceAddress(Output.Selected)} to preview again." : "";

    private async Task ConfirmPreview(string code)
    {
        var retry = RetryPreview();
        var valid = code == TerminalCode && _terminalRevision == Output.SessionRevision &&
            Reviewing && _review is { Action: "Start" or "Stop" or "Restart" } && !ImpactChanged;
        if (valid)
        {
            Output.Echo(Prompt, "confirm " + code, remember: false);
            await SubmitService(code);
            if (TerminalCode == null) return;
        }
        CancelService();
        Output.Answer((valid ? "Preview no longer valid. No action sent." :
            "Invalid confirmation code. Preview cancelled. No action sent.") + retry, "ERROR");
    }
}
