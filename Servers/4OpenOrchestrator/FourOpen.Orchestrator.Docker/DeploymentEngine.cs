using FourOpen.Communication;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

internal sealed partial class DeploymentEngine(HttpClient docker, Catalog catalog, string node, string directory)
{
    private readonly SemaphoreSlim _writer = new(1, 1);
    private const string Prefix = "io.4open.";
    private string Owner(string name) => Path.Combine(directory, name + ".id");
    private static string Escape(string value) => Uri.EscapeDataString(value);
    private static string ContainerId(string id) =>
        id.Length == 64 && id.All(char.IsAsciiHexDigitLower) ? "containers/" + id : throw new InvalidDataException();

    private async Task<JsonNode> Get(string path, CancellationToken token) =>
        await docker.GetFromJsonAsync<JsonNode>(path, token) ?? throw new InvalidDataException();

    internal async Task<Reading[]> Inventory(CancellationToken token)
    {
        var filters = JsonSerializer.Serialize(new { label = new[] { Prefix + "instance=" + catalog.Instance,
            Prefix + "environment=" + catalog.Environment } });
        var containers = (await Get("containers/json?all=1&filters=" + Escape(filters), token)).AsArray();
        // A replacement can leave one extra labelled container during an interrupted handover.
        if (containers.Count > 257) throw new InvalidDataException();
        var result = new List<Reading>();
        await Parallel.ForEachAsync(containers, new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = 8 },
            async (container, ct) =>
            {
                var id = container!["Id"]!.GetValue<string>();
                var item = await Inspect(id, ct);
                if (item == null) return;
                lock (result) result.Add(item);
            });
        // An interrupted handover may leave two labelled containers. Never pick one for a write.
        var services = result.GroupBy(r => r.Name).Select(g => g.Count() == 1 ? g.First() :
            new Reading(g.Key, "conflict", "conflict", "", false, false, "conflict"))
            .OrderBy(r => r.Name).ToArray();
        return services.Length <= 256 ? services : throw new InvalidDataException();
    }

    private async Task<Reading?> Inspect(string id, CancellationToken ct)
    {
        var details = await Get(ContainerId(id) + "/json", ct);
        var config = details["Config"]!;
        var labels = config["Labels"]!;
        string? Label(string key) => (string?)labels[Prefix + key];
        var name = Label("name");
        if (!Names.Valid(name)) return null;
        var service = Names.Hash(new { catalog.Environment, catalog.Instance, Name = name });
        var state = details["State"]!;
        var owned = Label("node") == node && Label("service") == service &&
            (string?)details["Name"] == "/4open-" + service[..20].ToLowerInvariant() &&
            File.Exists(Owner(name!)) && await File.ReadAllTextAsync(Owner(name!), ct) == id;
        var generation = Names.Hash(new { id, started = (string?)state["StartedAt"], status = (string?)state["Status"] });
        string? shutdown = null;
        if (Label("map-shutdown") == "save-queue-v1" &&
            config["Env"]?.AsArray().Any(v => (string?)v == "FOUROPEN_MAP_SHUTDOWN=save-queue-v1") == true)
            shutdown = (string?)state["Status"] switch
            {
                "running" => "Ready",
                "created" => "Idle",
                "exited" when (int?)state["ExitCode"] == 0 && (bool?)state["OOMKilled"] == false &&
                    string.IsNullOrEmpty((string?)state["Error"]) => "Saved",
                _ => "Unconfirmed"
            };
        var item = new Reading(name!, id, generation, Label("digest") ?? "", (bool)state["Running"]!,
            owned, (string?)state["Health"]?["Status"], (string?)config["Image"], MapShutdown: shutdown);
        return item;
    }

    private async Task Post(string path, CancellationToken ct)
    {
        using var response = await docker.PostAsync(path, null, ct);
        response.EnsureSuccessStatusCode();
    }

    private async Task Prepare(Package p, bool allowProvision, CancellationToken ct)
    {
        var path = "images/" + p.Image + "/json";
        using var exists = await docker.GetAsync(path, ct);
        if (exists.StatusCode == HttpStatusCode.NotFound && allowProvision)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "images/create?fromImage=" + Escape(p.Image));
            using var pull = await docker.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            pull.EnsureSuccessStatusCode();
            await pull.Content.CopyToAsync(Stream.Null, ct);
        }
        else exists.EnsureSuccessStatusCode();
        var image = await Get(path, ct);
        if (!image["RepoDigests"]!.AsArray().Any(d => (string?)d == p.Image))
            throw new InvalidDataException("Unverified image");
        async Task Ensure(string kind, string name, bool provision)
        {
            var resource = kind + "/" + name;
            using var check = await docker.GetAsync(resource, ct);
            if (check.StatusCode == HttpStatusCode.NotFound && provision && allowProvision)
            {
                var labels = new Dictionary<string, string> { [Prefix + "instance"] = catalog.Instance,
                    [Prefix + "environment"] = catalog.Environment };
                using var created = await docker.PostAsJsonAsync(kind + "/create",
                    new { Name = name, Driver = kind == "networks" ? "bridge" : "local", Labels = labels }, ct);
                created.EnsureSuccessStatusCode();
            }
            else check.EnsureSuccessStatusCode();
            var info = await Get(resource, ct);
            if ((string?)info["Name"] != name || kind == "volumes" &&
                ((string?)info["Driver"] != "local" || info["Options"] is JsonObject { Count: > 0 }) ||
                kind == "networks" && (string?)info["Driver"] != "bridge")
                throw new InvalidDataException("Unsafe Docker resource");
        }
        if (p.Network != null) await Ensure("networks", p.Network, p.CreateNetwork);
        if (p.ConfigVolume != null) await Ensure("volumes", p.ConfigVolume, false);
        if (p.DataVolume != null) await Ensure("volumes", p.DataVolume, p.CreateDataVolume);
    }

    internal static object Configuration(ActionStep step, Package p)
    {
        var t = step.Target;
        var env = new List<string> { "DOTNET_ENVIRONMENT=Production" };
        if (t.Type is "Map" or "World")
        {
            env.Add($"{t.Type}__GroupId={t.Group}");
            env.Add($"{t.Type}__ServerId={t.Number}");
        }
        if (t.Type == "Map")
        {
            env.Add("Map__Channels=" + Convert.ToBase64String(t.Channels));
            env.Add("FOUROPEN_MAP_SHUTDOWN=save-queue-v1");
        }
        var mounts = new List<object>();
        if (p.ConfigVolume != null)
        {
            mounts.Add(new { Type = "volume", Source = p.ConfigVolume, Target = "/run/4open-config", ReadOnly = true });
            env.Add("DOTNET_CONTENTROOT=/run/4open-config");
        }
        if (p.DataVolume != null) mounts.Add(new { Type = "volume", Source = p.DataVolume, Target = "/var/lib/4open" });
        var ports = new Dictionary<string,object>();
        var exposed = new Dictionary<string,object>();
        if (p.ClientPort != 0)
        {
            string port = p.ClientPort + "/tcp";
            ports[port] = new[] { new { HostPort = p.PublishedPort.ToString() } };
            exposed[port] = new { };
        }
        return new
        {
            p.Image, Env = env, ExposedPorts = exposed,
            Labels = new Dictionary<string,string>
            {
                [Prefix + "environment"] = t.Environment, [Prefix + "instance"] = t.Instance,
                [Prefix + "service"] = t.ServiceId, [Prefix + "name"] = t.Name, [Prefix + "node"] = t.Node,
                [Prefix + "revision"] = step.Revision.ToString(), [Prefix + "digest"] = step.Digest
            },
            HostConfig = new
            {
                NetworkMode = p.Network ?? "none", Mounts = mounts, PortBindings = ports,
                NanoCpus = t.Cpu * 1_000_000_000L, Memory = t.MemoryMiB * 1048576L,
                CapDrop = new[] { "ALL" }, SecurityOpt = new[] { "no-new-privileges:true" },
                RestartPolicy = new { Name = "no" }, Privileged = false
            }
        };
    }

    private async Task<string> Create(ActionStep step, Package p, string name, CancellationToken ct)
    {
        using var response = await docker.PostAsJsonAsync("containers/create?name=" + name, Configuration(step, p), ct);
        response.EnsureSuccessStatusCode();
        var id = (await response.Content.ReadFromJsonAsync<JsonNode>(ct))!["Id"]!.GetValue<string>();
        _ = ContainerId(id);
        return id;
    }

    private async Task Claim(Target t, string id, CancellationToken ct)
    {
        var path = Owner(t.Name);
        await File.WriteAllTextAsync(path + ".tmp", id, ct);
        File.Move(path + ".tmp", path, true);
    }

    internal async Task<StepResult> Execute(ActionStep step, CancellationToken token)
    {
        var failure = new StepResult(step.OperationId, step.StepId, "Failed", null);
        var t = step.Target;
        Package p;
        try { p = catalog.Resolve(t); }
        catch (InvalidDataException) { return failure with { Reason = "CatalogMismatch" }; }
        var left = step.Deadline - DateTimeOffset.UtcNow;
        if (t.Node != node || t.Digest(p) != step.Digest || left <= TimeSpan.Zero || left > TimeSpan.FromMinutes(5) ||
            step.Action is not ("Drain" or "Prepare" or "Create" or "Start" or "Stop" or "Restart" or "Replace" or "Remove") ||
            step.Action == "Drain" && t is not { Type: "Map", State: "Stopped" } ||
            step.Action is "Start" or "Restart" && t.State != "Running" || step.Action == "Stop" && t.State != "Stopped")
            return failure;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(left);
        var ct = limit.Token;
        await _writer.WaitAsync(ct);
        bool changing = false;
        try
        {
            if (step.Action is "Prepare" or "Create" or "Replace") await Prepare(p, !step.Prepared, ct);
            var current = (await Inventory(ct)).SingleOrDefault(r => r.Name == t.Name);
            if (step.Action != "Prepare" && (current == null) != (step.Action == "Create") || current?.Managed == false ||
                current?.Id != step.ExpectedId || current?.Generation != step.ExpectedGeneration ||
                step.Action is "Drain" or "Start" or "Stop" or "Restart" && (current!.Image != p.Image || current.Digest != step.Digest))
                return failure with { Reason = "IdentityChanged" };
            if (step.Restore != null && !catalog.CanRestore(t, step.Restore, current))
                return failure with { Reason = "RollbackNotAuthorized" };
            if (step.Action == "Prepare")
                return failure with { Outcome = "Succeeded", Observed = current, PreparedDigest = step.Digest };

            if (step.Action == "Drain")
            {
                if (current is not { Running: true, MapShutdown: "Ready" })
                    return failure with { Reason = "MapShutdownUnsupported" };
                // Send only SIGTERM. A timeout must never promote this to SIGKILL.
                changing = true;
                var path = ContainerId(current.Id);
                await Post(path + "/kill?signal=SIGTERM", ct);
                await Post(path + "/wait?condition=not-running", ct);
                var stopped = await Inspect(current.Id, ct);
                var saved = stopped is { Managed: true, Running: false, MapShutdown: "Saved" } &&
                    stopped.Generation != current.Generation && stopped.Digest == step.Digest && stopped.Image == p.Image;
                return failure with { Outcome = saved ? "Succeeded" : "Unknown", Observed = stopped,
                    Reason = saved ? "MapSaved" : "SaveUnconfirmed" };
            }
            if (t.Type == "Map" && current is { Running: true, MapShutdown: not null })
                return failure with { Reason = "MaintenanceRequired" };
            changing = true;
            if (step.Action == "Replace") return await Replace(step, current!, p, ct);
            if (current != null && step.Action is "Stop" or "Remove" && current.Running)
                await Post(ContainerId(current.Id) + "/stop?t=30", ct);
            if (step.Action == "Remove")
            {
                await Delete(current!.Id, ct);
                File.Delete(Owner(t.Name));
            }
            var id = current?.Id;
            if (step.Action == "Create")
            {
                id = await Create(step, p, t.Container, ct);
                await Claim(t, id, ct);
                if (t.State == "Running") await Post(ContainerId(id) + "/start", ct);
            }
            if (step.Action is "Start" or "Restart")
                await Post(ContainerId(current!.Id) + (step.Action == "Start" ? "/start" : "/restart?t=30"), ct);
            var observed = step.Action != "Remove" && t.State == "Running"
                ? await ObserveStart(id!, ct)
                : (await Inventory(ct)).SingleOrDefault(r => r.Name == t.Name);
            var ok = step.Action == "Remove" ? observed == null : observed is { Managed: true } &&
                observed.Id == id && observed.Digest == step.Digest && observed.Image == p.Image &&
                observed.Running == (t.State == "Running") && (!observed.Running || observed.Health is null or "healthy");
            return failure with { Outcome = ok ? "Succeeded" : "Failed", Observed = observed,
                Reason = ok ? null : "StateNotReached" };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException or JsonException)
        {
            return changing ? failure with { Outcome = "Unknown", Reason = "InspectNode" }
                : failure with { Reason = "PreparationFailed" };
        }
        finally { _writer.Release(); }
    }
}
