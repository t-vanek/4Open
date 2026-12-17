extern alias DockerHelper;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FourOpen.Communication;
using FourOpen.Orchestrator.Host.Infrastructure;
using Engine = DockerHelper::DeploymentEngine;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed partial class AgentTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MaintenanceKeepsLoginClosedUntilMapsSaveAndRegister(bool saved)
    {
        var dir = Directory.CreateTempSubdirectory();
        var catalog = Pilot();
        var set = catalog.Sets["pilot"];
        set["login"] = new(Pause, "Login", ["alpha"]);
        set["world"] = new(Pause, "World", ["alpha"]);
        set["map"] = new(Pause, "Map", ["beta"]);
        var pins = new Dictionary<string, string> { ["alpha"] = new('A', 64), ["beta"] = new('B', 64) };
        var actor = new Operator(Guid.NewGuid(), 1, Guid.NewGuid());
        var clock = new Clock();
        var frames = new Dictionary<string, Inventory>();
        var samples = new Dictionary<string, Reading>();
        var yaml = Document().Split("  services:")[0] + """
              services:
                - {name: login, node: alpha, type: Login, state: Running}
              groups:
                - id: 1
                  world: {name: world, node: alpha, serverId: 1, state: Running}
                  maps:
                    - {name: map, node: beta, serverId: 1, state: Running, configuration: {channels: [2]}}
            """;
        var targets = Manifest.Read(yaml).Resolve(catalog);
        var journals = pins.Keys.ToDictionary(n => n, _ => Guid.NewGuid());
        Fleet OpenFleet()
        {
            var f = new Fleet(dir.FullName, catalog, pins, clock);
            foreach (var node in pins.Keys)
            {
                var hello = new Handshake(2, node, "lab", "eu", Guid.NewGuid(), journals[node]);
                var session = f.Open(hello, node, pins[node]);
                frames[node] = new(node, hello.Boot, session.Id, 0, hello.Journal, []);
            }
            return f;
        }
        var fleet = OpenFleet();
        Task<Work?> Report(string node)
        {
            var old = frames[node];
            var readings = targets.Where(t => t.Node == node && samples.ContainsKey(t.Name)).Select(t => samples[t.Name]);
            frames[node] = old with { Sequence = old.Sequence + 1, Services = readings.ToArray() };
            return fleet.Report(node, frames[node], (op, _) => Task.FromResult(op == actor));
        }
        Preview Plan(string phase) => fleet.Plan(actor, fleet.Export(null, true), transition: phase);
        string Field(string name) => JsonSerializer.SerializeToElement(fleet.Status()).GetProperty(name).GetString()!;
        async Task Finish(string name, string action, string? shutdown = null)
        {
            var node = targets.Single(t => t.Name == name).Node;
            var step = Assert.IsType<Work>(await Report(node)).Step;
            Assert.Equal(action, step.Action);
            Assert.Equal(name, step.Target.Name);
            var sample = samples[name] = new Reading(name, name + "-id", Guid.NewGuid().ToString(),
                step.Digest, step.Target.State == "Running", true, Image: Pause, MapShutdown: shutdown);
            fleet.Complete(node, new(step.OperationId, step.StepId, "Succeeded", sample));
        }
        try
        {
            await Report("alpha");
            await Report("beta");
            fleet.Apply(actor, fleet.Plan(actor, yaml).Hash, false);
            await Finish("login", "Create");
            await Finish("world", "Create");
            await Report("alpha");
            await Finish("map", "Create");
            await Report("beta");
            Assert.Throws<InvalidDataException>(() => Plan("On")); // old image without a shutdown contract
            samples["map"] = samples["map"] with { MapShutdown = "Ready" };
            await Report("beta");
            Assert.Throws<InvalidDataException>(() => Plan("Warmup"));
            var on = Plan("On");
            Assert.Equal(new[] { "Stop", "Drain", "Stop" }, on.Changes.Select(c => c.Action));
            fleet.Apply(actor, on.Hash, false);
            Assert.Null(await Report("beta"));
            await Finish("login", "Stop");
            Assert.Null(await Report("beta")); // must see the stopped login through inventory
            await Report("alpha");
            await Finish("map", "Drain", saved ? "Saved" : "Unconfirmed");
            Assert.Null(await Report("alpha"));
            fleet.Dispose();
            fleet = OpenFleet();
            await Report("beta");
            if (!saved)
            {
                Assert.Equal("Unknown", Field("Status"));
                Assert.Null(await Report("alpha"));
                Assert.Throws<InvalidDataException>(() => Plan("Warmup"));
                return;
            }
            await Finish("world", "Stop");
            await Report("alpha");
            Assert.Equal("On", Field("Maintenance"));
            Assert.Contains("state: Running", fleet.Export(null, true));
            Assert.Empty(fleet.Plan(actor, fleet.Export(null, true)).Changes);
            Assert.Throws<InvalidDataException>(() => Plan("Off"));
            fleet.Apply(actor, Plan("Warmup").Hash, false);
            await Finish("world", "Start");
            Assert.Null(await Report("beta"));
            await Report("alpha");
            await Finish("map", "Start", "Ready");
            await Report("beta");
            Assert.Equal("Warmup", Field("Maintenance"));
            Assert.Throws<InvalidDataException>(() => Plan("Off"));
            Assert.Throws<InvalidDataException>(() => fleet.Plan(actor, fleet.Export(null, true)));
            samples["map"] = samples["map"] with { Metrics = new(0) };
            await Report("beta");
            async Task Register(byte channel)
            {
                samples["world"] = samples["world"] with { Metrics = new(1, Maps: [new(1, 0, 7, [channel])]) };
                await Report("alpha");
            }
            await Register(1);
            Assert.Throws<InvalidDataException>(() => Plan("Off"));
            await Register(2);
            var release = Plan("Off");
            await Register(1);
            Assert.Throws<InvalidDataException>(() => fleet.Apply(actor, release.Hash, false));
            await Register(2);
            fleet.Apply(actor, Plan("Off").Hash, false);
            clock.Millis += 11000;
            Assert.Null(await Report("alpha")); // stale map telemetry after operator confirmation
            await Report("beta");
            await Finish("login", "Start");
            Assert.Equal("Off", Field("Maintenance"));
            Assert.Equal("Succeeded", Field("Status"));
        }
        finally { fleet.Dispose(); dir.Delete(true); }
    }

    [Fact]
    public async Task DockerDrainUsesSigtermAndChecksTheObservedExit()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("FOUROPEN_DOCKER_TEST") != "1") return;
        var dir = Directory.CreateTempSubdirectory();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var catalog = Pilot("lab" + Guid.NewGuid().ToString("N"));
        var package = catalog.Sets["pilot"]["map"] = new(Pause, "Map", ["alpha"]);
        var target = new Target("lab", catalog.Instance, "map", "alpha", "Map", 1, 1, "pilot", "Stopped", [], 0, 0);
        using var docker = DockerHelper::FourOpen.Containers.ContainerWire.Connect("/var/run/docker.sock");
        using var probe = DockerHelper::FourOpen.Containers.ContainerWire.Connect("/var/run/docker.sock");
        docker.BaseAddress = await DockerHelper::DockerEvents.Negotiate(probe);
        var controller = new Engine(docker, catalog, "alpha", dir.FullName);
        var step = new ActionStep(Guid.NewGuid(), Guid.NewGuid(), 1, "Drain", target,
            target.Digest(package), null, null, DateTimeOffset.UtcNow.AddSeconds(25));
        // The pause process is a stand-in for a signal-aware image. It does not exercise SQL.
        var body = JsonSerializer.SerializeToNode(Engine.Configuration(step, package))!;
        body["Labels"]!["io.4open.map-shutdown"] = "save-queue-v1";
        using var create = await docker.PostAsJsonAsync("containers/create?name=" + target.Container, body, ct);
        create.EnsureSuccessStatusCode();
        var id = (await create.Content.ReadFromJsonAsync<JsonNode>(ct))!["Id"]!.ToString();
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, "map.id"), id);
            using var start = await docker.PostAsync($"containers/{id}/start", null, ct);
            start.EnsureSuccessStatusCode();
            var before = Assert.Single(await controller.Inventory(ct));
            Assert.Equal("Ready", before.MapShutdown);
            var drain = step with { ExpectedId = id, ExpectedGeneration = before.Generation };
            Assert.Equal("Failed", (await controller.Execute(drain with { Action = "Stop" }, ct)).Outcome);
            var result = await controller.Execute(drain, ct);
            Assert.Equal("Succeeded", result.Outcome);
            Assert.Equal("Saved", result.Observed!.MapShutdown);
            Assert.False(result.Observed.Running);
        }
        finally
        {
            await docker.DeleteAsync($"containers/{id}?force=true&v=false");
            dir.Delete(true);
        }
    }
}
