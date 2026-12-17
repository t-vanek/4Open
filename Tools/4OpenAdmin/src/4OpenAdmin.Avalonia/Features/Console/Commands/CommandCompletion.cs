namespace FourOpen.Admin.Desktop;

public sealed partial class Workspace
{
    internal void CompleteTerminal(int direction = 1)
    {
        if (_session is not { } session) return;
        var snapshot = ReadTerminal(session);
        if (!snapshot.CanRead) return;
        IEnumerable<string> Choices()
        {
            var input = Output.CompletionInput.TrimStart();
            var verb = input.Split(' ')[0].ToLowerInvariant();
            var context = new CommandContext(this, session, snapshot);
            var active = VisibleCommands(context).Where(x => x.Decision.CanExecute)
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
            bool Suggest(string candidate) =>
                candidate.StartsWith(input, StringComparison.OrdinalIgnoreCase) &&
                TerminalCommand.Parse(candidate, out _) is { } parsed &&
                EvaluateCommand(definition, context, parsed).CanExecute;

            string[] targets = definition.Argument switch
            {
                CommandArgument.Monitor => ["infrastructure", "services", "maps"],
                CommandArgument.Patch => ["patch"],
                CommandArgument.Target => ["orchestrator", "agent"],
                _ => []
            };
            foreach (var target in targets)
            {
                var candidate = $"{verb} {target}";
                if (Suggest(candidate)) yield return candidate;
            }
            if (definition.TakesService)
            {
                foreach (var service in Output.Services)
                {
                    if (TerminalCommand.ServiceName(service) == "") continue;
                    var candidate = $"{verb} {ServiceAddress(service)}";
                    if (Suggest(candidate)) yield return candidate;
                }
            }

            // Keep the typed address (including single-digit numbers) and any spaces in a quoted group.
            const string quotedGroup = " --group \"";
            var groupStart = input.LastIndexOf(quotedGroup, StringComparison.OrdinalIgnoreCase);
            var prefix = groupStart >= 0 && !input[(groupStart + quotedGroup.Length)..].Contains('"')
                ? input[..(groupStart + 1)] : input[..(input.LastIndexOf(' ') + 1)];
            // Let the parser reject duplicate, conflicting and target-specific options.
            foreach (var option in definition.Options)
            {
                var start = prefix.EndsWith(option.Key + " ", StringComparison.OrdinalIgnoreCase)
                    ? prefix[..^(option.Key.Length + 1)] : prefix;
                IEnumerable<string> values = option.Key switch
                {
                    "--level" => ["warn", "error"],
                    "--sort" => option == CommandOption.Players ? ["players"] : ["desc", "asc"],
                    "--group" when definition.Argument == CommandArgument.Monitor &&
                        TerminalCommand.Parse(start, out _) is { ServiceList: true } list =>
                        Output.Services.Where(s => list.Argument != "maps" || s.Row.IsMap)
                            .Select(s => s.Target.Group.ToString()).Distinct(),
                    "--group" => Output.Services.DistinctBy(s => s.Target.Group).Select(GroupArgument),
                    "--interval" => ["5s"],
                    "--since" or "--history" => ["1h"],
                    "--last" => ["10"],
                    "--find" => ["text"],
                    _ => [""]
                };
                foreach (var value in values)
                {
                    var candidate = (start + option.Key + " " + value).TrimEnd();
                    if (!Suggest(candidate)) continue;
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
