using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FourOpen.Containers;

// Never accept an engine URL, container name, ID, timeout or flags from the caller.
internal sealed class Engine(HttpClient docker, string project)
{
    internal sealed record Target(string Id, ContainerState State);
    private readonly SemaphoreSlim _operation = new(1, 1);

    internal Task<Target?> Inspect(string service, CancellationToken token) =>
        ContainerWire.Services.Contains(service) ? InspectKnown(service, token) : Task.FromResult<Target?>(null);

    internal Task<Target?> Observe(uint address, CancellationToken token) =>
        ContainerWire.ObserverService(address) is { } service
            ? InspectKnown(service, token) : Task.FromResult<Target?>(null);

    private async Task<Target?> InspectKnown(string service, CancellationToken token)
    {
        var name = project + "-" + service;
        using var response = await docker.GetAsync($"v1.45/containers/{name}/json", token);
        if (!response.IsSuccessStatusCode) return null;
        using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(token));
        var root = json.RootElement;
        var labels = root.GetProperty("Config").GetProperty("Labels");
        bool Label(string key, string value) =>
            labels.TryGetProperty("com.docker.compose." + key, out var item) && item.GetString() == value;
        if (root.GetProperty("Name").GetString() != "/" + name || !Label("project", project) ||
            !Label("service", service) || !Label("oneoff", "False")) return null;
        var id = root.GetProperty("Id").GetString();
        if (id is not { Length: 64 } || !id.All(char.IsAsciiHexDigit)) return null;
        var state = root.GetProperty("State");
        string? status = state.GetProperty("Status").GetString();
        if (status is not ("exited" or "created" or "running")) return null;
        var started = state.GetProperty("StartedAt").GetString();
        var finished = state.GetProperty("FinishedAt").GetString();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{id}/{started}/{finished}/{status}"));
        return new(id, new(new Guid(hash.AsSpan(0, 16)), status == "running"));
    }

    internal Task<int> Change(string service, string action, Guid identity, CancellationToken token) =>
        ContainerWire.Services.Contains(service) ? ChangeKnown(service, action, identity, token) : Task.FromResult(409);

    internal Task<int> ChangeAssigned(uint address, string action, Guid identity, long startByUtcMs, CancellationToken token) =>
        ContainerWire.ObserverService(address) is { } service
            ? ChangeKnown(service, action, identity, token, startByUtcMs) : Task.FromResult(409);

    private async Task<int> ChangeKnown(string service, string action, Guid identity, CancellationToken token, long? startByUtcMs = null)
    {
        // Never escalate a graceful stop to a forced kill.
        string? command = action switch
        {
            "Start" => "start", "Stop" => "stop?t=-1", "Restart" => "restart?t=-1", _ => null
        };
        if (command == null || !await _operation.WaitAsync(0, token)) return 409;
        try
        {
            var target = await InspectKnown(service, token);
            if (target == null || target.State.Identity != identity || target.State.Running == (action == "Start") ||
                startByUtcMs <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                return 409;
            // Bind the effect to the full ID so replacing a named container cannot redirect a command.
            using var response = await docker.PostAsync($"v1.45/containers/{target.Id}/{command}", null, token);
            if (response.StatusCode != HttpStatusCode.NoContent) return 502;
            var after = await InspectKnown(service, token);
            return after?.Id == target.Id && after.State.Running == (action != "Stop") &&
                after.State.Identity != identity ? 204 : 502;
        }
        finally { _operation.Release(); }
    }
}
