using System.Text.Json;
using System.Text.Json.Serialization;
using FourOpen.Admin.Client;
using FourOpen.Admin.Client.Discovery;

const string usage = """
    4OpenAdmin.Console 0.5.6
    Check GameWorld v2 locally without signing in: 4OpenAdmin.Console --validate-world FILE
    YAML editor: 4OpenAdmin.Console --edit-yaml FILE
                 4OpenAdmin.Console --infrastructure https://control.example.org [edit [REVISION|FILE]]
    Infrastructure: 4OpenAdmin.Console --infrastructure https://control.example.org status|history|export [revision]|preview FILE|apply FILE|restart NAME|rollback REVISION|acknowledge OPERATION
    GameWorld v2 lab: 4OpenAdmin.Console --infrastructure https://control.example.org world-edit [FILE]|world-restart FILE [SERVICE]|world-status PLAN_ID|world-verify PLAN_ID|world-history|world-population CHANNEL
    V2: 4OpenAdmin.Console --discover [--profile NAME]
    V2: 4OpenAdmin.Console --server https://control.example.org
    Sign in via the system browser. Use help in the session for v2 commands.
    Usage: 4OpenAdmin.Console --user NAME [--host HOST] [--port PORT] [--stdin] [--probe-seconds N]
           [--log-level debug|info|warning|error]
    Default: 127.0.0.1:3615, operator login. Use your own account and a private tunnel for plaintext TCP.
    --probe-seconds sets the idle check interval (default 30, 0 disables).
    --stdin reads the password on the first input line, followed by commands.
    --log-level enables structured JSON log entries on stderr alongside notices.
    Commands: services, machines, groups, refresh, preversions, monitor, events, diagnostics, disconnect, help
    Write: autostart on | autostart off (global service setting, requires Service authority)
    """;
if (args.Contains("--help") || args.Length == 0)
{
    Console.WriteLine(usage);
    return 0;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
try
{
    if (args is ["--validate-world", var worldPath])
        return ValidateWorldFile(worldPath);
    if (args is ["--edit-yaml", var yamlPath])
        return await YamlConsoleEditor.Open(null, yamlPath, stop.Token);
    if (args is ["--infrastructure", var origin, .. var infraCommand])
        return await InfrastructureConsole.Run(new Uri(origin), infraCommand, stop.Token);
    if (args is ["--server", _] or ["--discover"] or ["--discover", "--profile", _])
    {
        var options = args[0] == "--server"
            ? new DiscoveryOptions([new("Orchestrator", [args[1]])]) : DiscoveryOptions.Load();
        var result = await new ControlServerResolver(options).DiscoverAsync(args.Length == 3 ? args[2] : null, stop.Token);
        if (result.Server == null)
        {
            Console.Error.WriteLine("Choose an environment with --discover --profile NAME");
            foreach (var name in result.Profiles) Console.Error.WriteLine(name);
            return 1;
        }
        Console.WriteLine($"Verified {result.Server.Name} ({result.Server.Issuer})");
        return await ControlConsole.Run(result.Server.Issuer, stop.Token);
    }
    var host = "127.0.0.1";
    int port = 3615;
    string? user = null;
    bool stdin = false;
    AdminLogLevel? level = null;
    int probeSeconds = 30;
    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--host" when i + 1 < args.Length: host = args[++i]; break;
            case "--port" when i + 1 < args.Length && int.TryParse(args[++i], out port): break;
            case "--user" when i + 1 < args.Length: user = args[++i]; break;
            case "--operator": break; // accepted for existing operator scripts
            case "--probe-seconds" when i + 1 < args.Length && int.TryParse(args[++i], out probeSeconds)
                && probeSeconds is >= 0 and <= 86400: break;
            case "--stdin": stdin = true; break;
            case "--log-level" when i + 1 < args.Length:
                level = args[++i].ToLowerInvariant() switch
                {
                    "debug" => AdminLogLevel.Debug,
                    "info" => AdminLogLevel.Information,
                    "warning" => AdminLogLevel.Warning,
                    "error" => AdminLogLevel.Error,
                    _ => null
                };
                if (level is null) return UsageError();
                break;
            default: return UsageError();
        }
    }
    if (user is null || Console.IsInputRedirected != stdin) return UsageError();
    Console.Error.WriteLine("Control (Operator). Use your own account. Plaintext TCP, use only a trusted connection.");
    var json = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
    await using var log = level is null ? null : new AdminLog(
        entry => new ValueTask(Console.Error.WriteLineAsync(JsonSerializer.Serialize(entry, json))), level.Value);
    var secret = await PasswordAsync(stdin, stop.Token);
    IAdminSession connected;
    try
    {
        var client = new AdminClient
        {
            Log = log,
            ProbeInterval = probeSeconds == 0 ? null : TimeSpan.FromSeconds(probeSeconds)
        };
        connected = await client.ConnectAsync(new(host, port), user, secret, cancellationToken: stop.Token);
    }
    finally { Array.Clear(secret); }
    await using var session = connected;
    Console.WriteLine($"Connected: {session.Info.Role}, {session.Current.Services.Count} services.");
    while (!session.Completion.IsCompleted)
    {
        if (!stdin) Console.Write("4OpenAdmin> ");
        var input = Task.Run(Console.ReadLine, stop.Token);
        if (await Task.WhenAny(input, session.Completion).WaitAsync(stop.Token) == session.Completion) break;
        var command = (await input)?.Trim().ToLowerInvariant();
        if (session.LiveSnapshot is not { } snapshot) break;
        switch (command)
        {
            case null or "disconnect" or "exit" or "quit": return 0;
            case "diagnostics":
                var d = session.Diagnostics;
                var r = d.Requests;
                Console.WriteLine($"Session {d.SessionId} since {d.StartedAt:O} | frames sent {d.FramesSent} received {d.FramesReceived}");
                Console.WriteLine($"Requests accepted {r.Accepted} shared {r.Shared} rejected {r.Rejected} pending {r.Pending} succeeded {r.Succeeded} failed {r.Failed} cancelled {r.Cancelled}");
                Console.WriteLine($"Probes {d.ProbesStarted} last success {d.LastProbeSuccess:O} disabled by {d.ProbeDisabledBy}");
                if (r.LastDuration is { } elapsed) Console.WriteLine($"Last request {elapsed.TotalMilliseconds:F2} ms");
                Console.WriteLine($"Events published {d.EventsPublished} dropped {d.DeliveriesDropped} handler failures {d.HandlerFailures}");
                if (log is not null) Console.WriteLine($"Log dropped {log.DroppedCount} write failures {log.WriteFailures}");
                break;
            case "services": PrintServices(snapshot); break;
            case "machines":
                foreach (var (id, name) in snapshot.Machines.OrderBy(p => p.Key))
                {
                    var metrics = snapshot.MachineSamples.TryGetValue(id, out var s)
                        ? $"CPU {s.Cpu} MEM {s.Memory} NET {s.Network} at {s.ReceivedAt:O}" : "no sample";
                    Console.WriteLine($"{id}  {Clean(name)}  {metrics}");
                }
                break;
            case "groups":
                foreach (var (id, name) in snapshot.Groups.OrderBy(p => p.Key))
                    Console.WriteLine($"{id}  {Clean(name)}");
                break;
            case "autostart on" or "autostart off":
                try
                {
                    var enabled = command == "autostart on";
                    var result = await session.Requests.SendAsync(new SetAutoStartRequest(enabled), stop.Token);
                    if (result.Outcome == WriteOutcome.Observed)
                        Console.WriteLine($"Observed auto-start: {enabled}");
                    else
                    {
                        Console.Error.WriteLine("Auto-start outcome unknown. Verify the current state before retrying.");
                        if (stdin) return 1;
                    }
                }
                catch (UnauthorizedAccessException)
                {
                    PrintError(AdminErrorCode.AccessDenied);
                    if (stdin) return 1;
                }
                break;
            case "refresh":
                try
                {
                    var reply = await session.Requests.SendAsync(new GetServicesRequest(), stop.Token);
                    PrintServices(reply.Snapshot);
                }
                catch (UnauthorizedAccessException) { PrintError(AdminErrorCode.AccessDenied); }
                break;
            case "preversions":
                try
                {
                    var reply = await session.Requests.SendAsync(new GetPreVersionsRequest(), stop.Token);
                    Console.WriteLine($"Preversion files: {reply.Files.Length}");
                    foreach (var file in reply.Files)
                        Console.WriteLine($"{file.BetaVersion}  {Clean(file.Path)}  {Clean(file.Name)}  {file.Size} B");
                }
                catch (UnauthorizedAccessException)
                {
                    Console.Error.WriteLine("AccessDenied: Preversions require an All or Control operator.");
                }
                break;
            case "events":
                await using (var events = session.Events.Subscribe<SnapshotChanged>(PrintEvent))
                {
                    Console.WriteLine("Live events. Press Enter to return or Ctrl+C to exit.");
                    await Task.WhenAny(Task.Run(Console.ReadLine, stop.Token), events.Completion).WaitAsync(stop.Token);
                    if (events.Error is not null) PrintError(AdminErrorCode.Handler);
                    if (events.DroppedCount > 0) Console.Error.WriteLine($"Skipped events: {events.DroppedCount}");
                }
                break;
            case "monitor":
                Console.WriteLine("Monitoring. Press Enter to return or Ctrl+C to exit.");
                using (var watching = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
                {
                    var done = Task.Run(Console.ReadLine, stop.Token);
                    var updates = MonitorAsync(session, watching.Token);
                    await Task.WhenAny(done, updates);
                    watching.Cancel();
                    try { await updates; }
                    catch (OperationCanceledException) when (watching.IsCancellationRequested) { }
                    stop.Token.ThrowIfCancellationRequested();
                }
                break;
            case "help": Console.WriteLine(usage); break;
            case "": break;
            default: Console.Error.WriteLine("Unknown command. Type help."); break;
        }
    }
    Console.Error.WriteLine($"Disconnected: {await session.Completion}");
    return 1;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 130; }
catch (DiscoveryException ex)
{
    Console.Error.WriteLine($"Discovery failed ({ex.Reason}). Check the trusted profile, DNS, VPN and HTTPS certificate.");
    return 1;
}
catch (ControlException ex) when (ex.Code == "CallbackUnavailable")
{
    Console.Error.WriteLine("Cannot listen on 127.0.0.1:49174. Close another sign-in and retry.");
    return 1;
}
catch (Exception ex)
{
    PrintError(AdminErrors.Classify(ex));
    return 1;
}

static int UsageError()
{
    Console.Error.WriteLine(usage);
    return 1;
}

static int ValidateWorldFile(string path)
{
    try
    {
        var yaml = YamlDraftFile.ReadWorld(path);
        Console.WriteLine(YamlConsoleEditor.ValidateWorld(new YamlBuffer(yaml)));
        return 0;
    }
    catch (InvalidDataException ex)
    {
        Console.Error.WriteLine($"GameWorld check failed. {ex.Message}");
    }
    catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
    {
        Console.Error.WriteLine("Cannot read GameWorld file. Check access and UTF-8 encoding.");
    }
    return 1;
}

static void PrintError(AdminErrorCode code) =>
    Console.Error.WriteLine($"{code}: {AdminErrors.Describe(code)}");

static async Task<char[]> PasswordAsync(bool stdin, CancellationToken ct)
{
    if (stdin) return (await Console.In.ReadLineAsync(ct) ?? "").ToCharArray();
    Console.Error.Write("Password: ");
    var buffer = new char[50];
    var count = 0;
    try
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!Console.KeyAvailable) { await Task.Delay(30, ct); continue; }
            var key = Console.ReadKey(true);
            if (key.Key == ConsoleKey.Enter) return buffer[..count];
            if (key.Key == ConsoleKey.Backspace && count > 0) buffer[--count] = default;
            if (char.IsControl(key.KeyChar)) continue;
            if (count == buffer.Length) throw new ArgumentException("Password exceeds 50 characters.");
            buffer[count++] = key.KeyChar;
        }
    }
    finally { Array.Clear(buffer); Console.Error.WriteLine(); }
}

static async Task MonitorAsync(IAdminSession session, CancellationToken ct)
{
    await foreach (var snapshot in session.WatchAsync(ct))
    {
        if (session.Completion.IsCompleted) break;
        PrintServices(snapshot);
        await Task.Delay(1000, ct);
    }
}

static string Clean(string name) => string.Concat(name.Where(c => !char.IsControl(c)));

static void PrintServices(ClusterSnapshot snapshot)
{
    Console.WriteLine($"Revision {snapshot.Revision} | auto-start {snapshot.AutoStart} | status {snapshot.StatusReceivedAt:O}");
    foreach (var s in snapshot.Services.Values.OrderBy(s => s.Id.Value))
    {
        var metrics = snapshot.ServiceSamples.TryGetValue(s.Id, out var m)
            ? $"users {m.Users} active {m.ActiveUsers} ping {m.PingMs}ms at {m.ReceivedAt:O}" : "no sample";
        Console.WriteLine($"{s.Id.Value}  {Clean(s.Name)}  group {s.GroupId} machine {s.MachineId}  {s.Status}  {metrics}");
    }
}

static ValueTask PrintEvent(SnapshotChanged item, CancellationToken ct)
{
    ct.ThrowIfCancellationRequested();
    var text = item switch
    {
        ServiceStatusChanged s => $"service {s.ServiceId.Value} {s.Previous} -> {s.Current}",
        AutoStartChanged a => $"auto-start {a.Enabled}",
        MachineSampleReceived m => $"machine {m.MachineId} CPU {m.Sample.Cpu} MEM {m.Sample.Memory} NET {m.Sample.Network}",
        ServiceSampleReceived s => $"service {s.ServiceId.Value} users {s.Sample.Users} ping {s.Sample.PingMs}ms",
        _ => "service inventory updated"
    };
    Console.WriteLine($"[{item.Snapshot.Revision}] {text}");
    return ValueTask.CompletedTask;
}
