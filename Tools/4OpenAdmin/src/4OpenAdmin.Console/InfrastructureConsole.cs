using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FourOpen.Admin.Client;

internal static class InfrastructureConsole
{
    private const string Help = """
        status                    Show nodes, containers and service checks
        wait [OPERATION]          Follow one operation until it ends (Esc stops watching)
        edit [REVISION|FILE]      Edit live YAML, a prior revision or a local file
        history                   List the latest deployment events
        export [REVISION]         Print YAML rebased to the current revision
        preview FILE | apply FILE Review a local manifest
        maintenance on            Stop Login, save and stop Maps, then stop Worlds
        maintenance warmup        Start Worlds and Maps with Login closed
        maintenance off           Verify registration and reopen Login
        restart NAME              Review a service restart
        world-edit [FILE]         Edit GameWorld v2 locally and review installed host restarts (lab)
        world-restart FILE [SERVICE]  Review one Game Host restart or all if SERVICE is omitted (lab)
                                     Quote file paths with spaces.
        world-status PLAN_ID      Read the recorded status without contacting Agents
        world-verify PLAN_ID      Look up uncertain results without restarting
        world-history             List your recent Game Host restart plans
        world-population CHANNEL  Show player count, region coverage and sample age (0 to 255)
        rollback REVISION         Review an earlier definition
        acknowledge OPERATION     Release an expired, uncertain operation after inspection
        help | exit
        """;

    private static string Secret(string label)
    {
        Console.Error.Write(label + "  ");
        var secret = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(true);
            if (key.Key == ConsoleKey.Escape) throw new OperationCanceledException();
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace && secret.Length > 0) secret.Length--;
            if (!char.IsControl(key.KeyChar) && secret.Length < 256) secret.Append(key.KeyChar);
        }
        Console.Error.WriteLine();
        return secret.ToString();
    }

    internal static async Task<int> Run(Uri issuer, string[] args, CancellationToken token)
    {
        if (Console.IsInputRedirected || issuer.Scheme != "https" || issuer.UserInfo != "" ||
            issuer.AbsolutePath != "/" || issuer.Query != "" || issuer.Fragment != "")
            throw new ArgumentException("Use an HTTPS origin and an interactive terminal.");
        Console.Error.WriteLine($"4OpenAdmin   {issuer.GetLeftPart(UriPartial.Authority)}");
        Console.Error.Write("Operator  ");
        var login = Console.ReadLine() ?? "";
        using var session = await InfrastructureSession.SignIn(issuer, login, Secret("Password"), Secret("MFA"), token);
        if (args.Length != 0) return await Execute(session, args, token);

        Console.WriteLine(Help);
        await Execute(session, ["status"], token);
        while (!token.IsCancellationRequested)
        {
            Console.Write("4open> ");
            var input = Console.ReadLine()?.Trim();
            if (input is null or "exit" or "quit") break;
            if (input.Length == 0) continue;
            try { await Execute(session, ParseCommand(input), token); }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or FormatException or ArgumentException)
            {
                Console.Error.WriteLine(string.Concat(ex.Message.Where(c => !char.IsControl(c))));
            }
        }
        return 0;
    }

    internal static string[] ParseCommand(string input)
    {
        var command = input.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (command is ["world-restart", var rest])
        {
            if (!rest.Contains('"')) return input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int end = rest.IndexOf('"', 1);
            if (rest[0] != '"' || end <= 1 || end + 1 < rest.Length && rest[end + 1] != ' ')
                throw new InvalidDataException("Use world-restart FILE [SERVICE]. Quote file paths with spaces.");
            var path = rest[1..end];
            return end + 1 == rest.Length ? [command[0], path] : [command[0], path, rest[(end + 1)..].TrimStart()];
        }
        if (command.Length == 2) command[1] = command[1].Trim('"');
        return command;
    }

    internal static string Describe(JsonNode plan)
    {
        var result = new StringBuilder();
        result.AppendLine($"{plan["environment"]} / {plan["instance"]}   revision {plan["revision"]}   {plan["mode"]}");
        if (plan["transition"] != null || (string?)plan["maintenance"] is "On" or "Warmup")
            result.AppendLine((string?)plan["maintenance"] switch
            {
                "On" => "Maintenance ON. Login, Maps and Worlds stay stopped. YAML run states are preserved.",
                "Warmup" => "Maintenance WARMUP. Verify World registrations and service checks before reopening Login.",
                _ => "Maintenance OFF. Confirm functional checks are complete before admitting players."
            });
        if (plan["mode"]!.ToString() == "Observe") result.AppendLine("Observe only. No actions will run.");
        var changes = plan["changes"]!.AsArray();
        if (changes.Count == 0) result.AppendLine("No container changes. Check the desired configuration.");
        if (changes.Any(c => (bool?)c!["prepared"] == true))
            result.AppendLine("Prepare images on all affected nodes before any service interruption.");
        foreach (var c in changes)
        {
            var t = c!["target"]!;
            result.AppendLine($"{c["action"]}  {t["name"]}  on {t["node"]}   {t["type"]} {t["group"]}/{t["number"]}");
            result.AppendLine($"  {t["packageSet"]}   {t["state"]}   CPU {t["cpu"]}   RAM {t["memoryMiB"]} MiB");
            if (c["action"]!.ToString() is "Create" or "Replace" && c["image"] != null)
                result.AppendLine($"  Image {c["image"]}");
            if (c["action"]!.ToString() == "Replace")
                result.AppendLine(c["restore"] is { } restore
                    ? $"  On failed startup restore this service to {restore["packageSet"]}. Other changes remain."
                    : "  No automatic rollback. Manual recovery may be required.");
            if (t["channels"]?.ToString() is { Length: > 0 } channels)
                result.AppendLine("  Channels " + string.Join(", ", Convert.FromBase64String(channels)));
            if ((string?)c["action"] == "Drain")
                result.AppendLine("  Disconnect players and wait for Map SQL save confirmation.");
            if (c["action"]!.ToString() is "Drain" or "Stop" or "Restart" or "Replace" or "Remove")
                result.AppendLine("  Service interruption. Players may disconnect.");
        }
        result.Append($"Expires {plan["until"]}   Code {plan["hash"]!.ToString()[..12]}");
        return result.ToString();
    }

    internal static string Progress(JsonNode state)
    {
        if (state["operationId"] == null) return "No deployment yet.";
        var status = (string)state["status"]!;
        var text = $"{state["operationId"]}   revision {state["revision"]}   {status}";
        if (state["maintenance"] != null) text += $"   Maintenance {state["maintenance"]}";
        if (state["currentStep"] is { } step)
        {
            var target = step["target"]!;
            text += $"   {(int)state["cursor"]! + 1}/{state["stepCount"]} {step["action"]} {target["name"]} on {target["node"]}";
        }
        if (state["last"]?["reason"]?.ToString() is { Length: > 0 and <= 64 } reason && reason.All(char.IsAsciiLetterOrDigit))
            text += "   " + reason;
        if (status == "RolledBack")
            text += "\nPrevious container restored for this service. Review status and approve the desired revision.";
        if (status == "Unknown" || (bool?)state["overdue"] == true)
            text += "\nInspect the node and journal before acknowledging. The operation may have run.";
        return text;
    }

    private static async Task<int> Execute(InfrastructureSession session, string[] args, CancellationToken token)
    {
        if (args is ["world-edit" or "world-history"] or ["world-restart", _, _] or
            ["world-edit" or "world-restart" or "world-status" or "world-verify" or "world-population", _])
            return await GameWorldConsole.Run(session, args, token);
        if (args is not (["wait" or "status" or "history" or "export" or "edit"] or
            ["maintenance", "on" or "warmup" or "off"] or
            ["wait" or "edit" or "export" or "preview" or "apply" or "restart" or "rollback" or "acknowledge", _]))
        {
            Console.WriteLine(Help);
            return args is ["help"] ? 0 : 1;
        }
        if (args[0] == "edit")
            return await YamlConsoleEditor.Open(session, args.ElementAtOrDefault(1), token);
        Task<string> Request(string path, bool write = false, object? body = null) =>
            session.Request(path, token, write, body);
        static void Print(string json) => Console.WriteLine(JsonSerializer.Serialize(
            JsonSerializer.Deserialize<JsonElement>(json), new JsonSerializerOptions { WriteIndented = true }));
        static bool Confirm(string expected)
        {
            if (Console.IsInputRedirected || Console.IsOutputRedirected) return false;
            Console.WriteLine($"Type {expected} to confirm");
            return Console.ReadLine() == expected;
        }

        if (args[0] == "wait")
        {
            var id = args.Length == 2 ? args[1] : JsonNode.Parse(await Request("status"))!["operationId"]?.ToString();
            if (id == null) { Console.Error.WriteLine("No deployment yet."); return 1; }
            var path = "operations/" + Guid.Parse(id).ToString("D");
            string? last = null;
            while (true)
            {
                var response = await Request(path);
                var state = JsonNode.Parse(response)!;
                var line = Progress(state);
                if (!Console.IsOutputRedirected && line != last) Console.WriteLine(line);
                last = line;
                if ((string?)state["status"] is not ("Pending" or "Issued") || (bool?)state["overdue"] == true)
                {
                    if (Console.IsOutputRedirected) Print(response);
                    return (string?)state["status"] == "Succeeded" ? 0 : 1;
                }
                if (Console.KeyAvailable && Console.ReadKey(true).Key == ConsoleKey.Escape) return 2;
                await Task.Delay(1000, token);
            }
        }
        if (args[0] == "status")
        {
            var snapshot = await Request("status");
            if (Console.IsOutputRedirected) { Print(snapshot); return 0; }
            var state = JsonNode.Parse(snapshot)!;
            Console.WriteLine($"{state["environment"]} / {state["instance"]}");
            Console.WriteLine(Progress(state));
            foreach (var node in state["nodes"]!.AsArray())
            {
                bool online = (bool)node!["online"]!;
                Console.WriteLine($"  {node["name"]}   {(online ? "ONLINE" : "OFFLINE")}");
                if (!online) continue;
                if (node["services"]!.AsArray().Count == 0) Console.WriteLine("    No registered services.");
                foreach (var service in node["services"]!.AsArray())
                {
                    var mode = !(bool)service!["managed"]! ? "Unclaimed" : (bool)service["running"]! ? "Running" : "Stopped";
                    string counts = service["metrics"] is { } metrics ? $"   {metrics["connections"]} connections" : "";
                    string save = service["mapShutdown"] is { } receipt ? $"   Map shutdown {receipt}" : "";
                    Console.WriteLine($"    {service["name"]}   {mode}{counts}{save}");
                }
            }
            foreach (var v in state["verification"]!.AsArray())
            {
                var world = v!["registration"] != null ? $"   World {v["registration"]} {v["generation"]}" : "";
                Console.WriteLine($"  {v["name"]}   {v["container"]}   Monitor {v["monitor"]}{world}");
            }
        }
        else if (args[0] == "history") Print(await Request("history"));
        else if (args[0] == "acknowledge")
        {
            var id = Guid.Parse(args[1]).ToString();
            Console.WriteLine("Only release after verifying the previous operation has stopped on the node.");
            if (!Confirm(id)) return 2;
            await Request("acknowledge/" + id, true);
        }
        else
        {
            JsonNode plan;
            if (args[0] == "maintenance")
            {
                var phase = args[1] switch { "on" => "On", "warmup" => "Warmup", _ => "Off" };
                plan = JsonNode.Parse(await Request("maintenance/" + phase, true))!;
            }
            else
            {
                var yaml = args[0] switch
                {
                    "preview" or "apply" => await File.ReadAllTextAsync(args[1], token),
                    "restart" => await Request("draft"),
                    _ => await Request(args.Length == 2 ? "draft?revision=" + long.Parse(args[1]) : "draft")
                };
                if (args[0] == "export") { Console.Write(yaml); return 0; }
                plan = JsonNode.Parse(await Request("preview", true, new { yaml, restart = args[0] == "restart" ? args[1] : null }))!;
            }
            Console.WriteLine(Describe(plan));
            if (args[0] == "preview") return 0;
            var hash = plan["hash"]!.ToString();
            if (!Confirm(hash[..12])) return 2;
            Print(await Request("confirm/" + hash, true));
        }
        return 0;
    }
}
