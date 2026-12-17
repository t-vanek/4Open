using System.Globalization;
using System.Net;
using System.Text;
using FourOpen.Admin.Client;
using FourOpen.Game.Configuration;

internal static class GameWorldConsole
{
    internal sealed record Result(string Text, int Exit, bool ReviewAgain = false);

    internal static byte PopulationChannel(string text)
    {
        if (text.Length is < 1 or > 3 || !text.All(char.IsAsciiDigit) ||
            !byte.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out byte channel))
            throw new InvalidDataException("Expected a channel number from 0 to 255.");
        return channel;
    }

    internal static string Describe(GameHostPopulation report)
    {
        static string Number(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "?";
        return $"{report.Environment}/{report.World} channel {report.Channel}: {report.Status}, " +
            $"players {Number(report.KnownPlayers)}, regions {Number(report.CoveredRegions)}/{Number(report.ExpectedRegions)}, " +
            $"oldest {Number(report.OldestAgeMs)} ms";
    }

    internal static async Task<GameHostPlan> Preview(GameHostClient hosts, string yaml, CancellationToken token,
        string? service = null)
    {
        var world = GameWorldManifest.Read(yaml);
        var plan = service == null ? await hosts.PreviewAsync(yaml, token)
            : await hosts.PreviewHostAsync(yaml, service, token);
        CheckScope(world, plan, service);
        return plan;
    }

    internal static void CheckScope(GameWorldManifest world, GameHostPlan plan, string? service = null)
    {
        var placement = world.Spec.Placement;
        // The placement bounds describe the installed world, not a single-host restart.
        bool matches = service == null
            ? plan.Targets.Length >= placement.MinHosts && plan.Targets.Length <= placement.MaxHosts
            : plan.Targets is [var target] && target.Service == service;
        if (world.Metadata.Environment != plan.Environment || world.Metadata.Name != plan.World ||
            world.Metadata.BaseRevision != plan.Revision || !matches ||
            plan.Targets.Any(t => !placement.EligibleNodes.Contains(t.Node)))
            throw new InvalidDataException("Game Host plan does not match the requested world, revision or placement.");
    }

    internal static string Describe(GameHostPlan plan, bool singleHost = false)
    {
        var text = new StringBuilder();
        text.AppendLine($"Plan {plan.PlanId:D}   {plan.Phase}   {plan.Environment}/{plan.World}   revision {plan.Revision}");
        text.AppendLine($"Operator {plan.OperatorId:D}   Approval expires {plan.ExpiresAt:u}");
        if (plan.Approval != null)
        {
            text.AppendLine(singleHost
                ? $"Restart only Game Host {plan.Targets[0].Service} on {plan.Targets[0].Node}. No YAML changes will be deployed."
                : "Restart installed Game Hosts in order. No YAML changes will be deployed.");
            text.AppendLine("Requires restart and audit access. Players may disconnect.");
            text.AppendLine(singleHost
                ? "A completed restart cannot be rolled back."
                : "A failed step stops the group. Completed restarts cannot be rolled back.");
        }
        for (int i = 0; i < plan.Targets.Length; i++)
        {
            var target = plan.Targets[i];
            var state = plan.Phase == "Preview" ? "Restart" : target.Outcome ?? "Not issued";
            text.AppendLine($"{i + 1}. {target.Service} on {target.Node}   generation {target.Generation}   {state}");
            text.AppendLine($"   Container {target.ContainerId}");
            text.AppendLine($"   Process {target.ProcessId:D}   Operation {target.OperationId:D}");
        }
        if (plan.Targets.Any(t => t.Outcome == "Unknown"))
            text.AppendLine($"Do not retry. Look up the original result with world-verify {plan.PlanId:D}.");
        else if (plan.Phase == "Pending")
            text.AppendLine($"Follow the recorded steps with world-status {plan.PlanId:D}.");
        else if (plan.Targets.Any(t => t.Outcome == "Succeeded"))
            text.AppendLine("A restart receipt does not establish game readiness.");
        return text.ToString().TrimEnd();
    }

    private static int ExitCode(GameHostPlan plan) =>
        plan.Phase == "Closed" && plan.Targets.All(t => t.Outcome == "Succeeded") ? 0 : 1;

    internal static async Task<Result> Confirm(GameHostClient hosts, GameHostPlan plan, CancellationToken token)
    {
        if (plan.ExpiresAt <= DateTimeOffset.UtcNow)
            return new("Approval expired. Request a new preview.", 1, true);
        try
        {
            var result = await hosts.ConfirmAsync(plan, token);
            return new(Describe(result), ExitCode(result));
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            return new($"HTTP 409. Check world-status {plan.PlanId:D} before a new preview.", 1, true);
        }
        catch (UnauthorizedAccessException)
        {
            return new($"Access denied. Check world-status {plan.PlanId:D} after signing in again.", 1);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or
            InvalidDataException or System.Text.Json.JsonException)
        {
            return LostResponse(plan.PlanId);
        }
    }

    internal static Result LostResponse(Guid id) =>
        new($"Plan {id:D}   Confirmation response lost or invalid. Do not retry. Run world-verify {id:D}.", 1);

    internal static string Error(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Conflict } =>
            "HTTP 409. Check the installed YAML, revision, inventory and permissions.",
        HttpRequestException { StatusCode: { } status } => $"Game Host request failed (HTTP {(int)status}).",
        HttpRequestException or OperationCanceledException => "Game Host request interrupted. Check the connection.",
        UnauthorizedAccessException => "Access denied. Check file access and Game Host permissions.",
        InvalidDataException => ex.Message,
        _ => "Cannot open the GameWorld file. Check access and UTF-8 encoding."
    };

    internal static async Task<int> Run(InfrastructureSession session, string[] args, CancellationToken token)
    {
        var hosts = session.GameHosts;
        try
        {
            if (args is ["world-population", var channel])
            {
                Console.WriteLine(Describe(await hosts.PopulationAsync(PopulationChannel(channel), token)));
                return 0;
            }
            if (args[0] == "world-history")
            {
                var plans = await hosts.HistoryAsync(token);
                if (plans.Length == 0) Console.WriteLine("No Game Host restart plans.");
                foreach (var plan in plans) Console.WriteLine(Describe(plan));
                return 0;
            }
            if (args[0] is "world-status" or "world-verify")
            {
                if (!Guid.TryParseExact(args[1], "D", out var id) || id == Guid.Empty)
                    throw new InvalidDataException("Expected a Game Host plan ID.");
                var current = args[0] == "world-status"
                    ? await hosts.StatusAsync(id, token) : await hosts.VerifyAsync(id, token);
                Console.WriteLine(Describe(current));
                return args[0] == "world-status" ? 0 : ExitCode(current);
            }
            if (Console.IsInputRedirected || Console.IsOutputRedirected)
                throw new InvalidDataException("Game Host restart review requires an interactive terminal.");
            if (args[0] == "world-edit")
                return await YamlConsoleEditor.Open(session, args.ElementAtOrDefault(1), token, world: true);
            if (args is not (["world-restart", _] or ["world-restart", _, _]))
                throw new InvalidDataException("Unknown GameWorld command.");
            var service = args.ElementAtOrDefault(2);
            var preview = await Preview(hosts, YamlDraftFile.ReadWorld(args[1]), token, service);
            Console.WriteLine(Describe(preview, singleHost: service != null));
            string code = preview.Approval![..12];
            Console.WriteLine($"Type {code} to confirm");
            if (Console.ReadLine() != code) { Console.WriteLine("Plan discarded."); return 2; }
            var result = await Confirm(hosts, preview, token);
            Console.WriteLine(result.Text);
            return result.Exit;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidDataException or
            UnauthorizedAccessException or NotSupportedException or HttpRequestException or TaskCanceledException)
        {
            Console.Error.WriteLine(Error(ex));
            return 1;
        }
    }
}
