namespace FourOpen.Admin.Desktop;

public sealed partial class Workspace
{
    internal void CompleteTerminal(int direction = 1)
    {
        if (_session is not { } session) return;
        var snapshot = ReadTerminal(session);
        if (!snapshot.CanRead) return;
        var frame = snapshot.Frame;
        IEnumerable<string> Choices()
        {
            var input = Output.CompletionInput.TrimStart();
            var verb = input.Split(' ')[0].ToLowerInvariant();
            var context = new CommandContext(this, session, snapshot);
            var active = VisibleCommands(context).Where(x => x.State == CommandAvailability.Available)
                .Select(x => x.Definition).ToArray();
            if (!input.Contains(' '))
            {
                foreach (var d in active)
                {
                    if (TerminalCode != null && d.Access != CommandAccess.Preview && d.Argument != CommandArgument.Help) continue;
                    yield return d.Argument == CommandArgument.Code ? d.Name + " " : d.Name;
                    if (d.Alias != null) yield return d.Alias;
                }
                yield break;
            }
            var definition = active.FirstOrDefault(d => d.Name == verb);
            if (definition == null) yield break;
            if (definition.Argument == CommandArgument.Help)
            {
                foreach (var d in active)
                {
                    yield return "help " + d.Name;
                    if (d.Alias != null) yield return "help " + d.Alias;
                }
                foreach (var option in definition.Options)
                {
                    if (option == CommandOption.Section || option == CommandOption.Category)
                    {
                        var names = active.Select(d => option == CommandOption.Section
                            ? d.Category.Section.Name : d.Category.Name).Distinct();
                        foreach (var name in names) yield return $"help {option.Key} {name}";
                    }
                    else yield return "help " + (option == CommandOption.Search ? "--find " : option.Key);
                }
                yield break;
            }
            if (TerminalCode != null) yield break;
            if (definition.Argument == CommandArgument.Monitor)
            {
                if (snapshot.CanMeasure) yield return "monitor infrastructure";
                yield return "monitor services";
                yield return "monitor maps";
            }
            if (definition.Argument == CommandArgument.Patch) yield return "check patch";
            if (definition.Argument == CommandArgument.Target)
            {
                yield return verb + " orchestrator";
                if (CanReadAgent(session)) yield return verb + " agent";
            }
            if (definition.TakesService)
                foreach (var s in Output.Services.Where(s => TerminalCommand.ServiceName(s) != "" && Available(s, verb, session, frame)))
                {
                    var address = verb + " " + TerminalCommand.Address(s);
                    yield return verb + " " + ServiceAddress(s, input.StartsWith(address + " -", StringComparison.OrdinalIgnoreCase));
                }
            var prefix = input[..(input.LastIndexOf(' ') + 1)];
            // Let the parser reject duplicate, conflicting and target-specific options.
            foreach (var option in definition.Options)
            {
                IEnumerable<string> values = option.Key switch
                {
                    "--level" => ["warn", "error"],
                    "--sort" => option == CommandOption.Players ? ["players"] : ["desc", "asc"],
                    "--group" when definition.Argument == CommandArgument.Monitor =>
                        Output.Services.Select(s => s.Target.Group.ToString()).Distinct(),
                    "--group" => [],
                    "--interval" => ["5s"],
                    "--since" or "--history" => ["1h"],
                    "--last" => ["10"],
                    "--find" => ["text"],
                    _ => [""]
                };
                var start = prefix.EndsWith(option.Key + " ", StringComparison.OrdinalIgnoreCase)
                    ? prefix[..^(option.Key.Length + 1)] : prefix;
                foreach (var value in values)
                {
                    var candidate = (start + option.Key + " " + value).TrimEnd();
                    if (TerminalCommand.Parse(candidate, out _) is not { } parsed ||
                        parsed.Argument == "infrastructure" && !snapshot.CanMeasure) continue;
                    if (parsed.TakesTarget && !Output.Services.Any(parsed.Matches)) continue;
                    yield return option.Key switch
                    {
                        "--last" => start + "--last ",
                        "--find" => start + "--find \"",
                        _ => candidate
                    };
                }
            }
        }
        Output.Complete(Choices(), direction);
    }
}
