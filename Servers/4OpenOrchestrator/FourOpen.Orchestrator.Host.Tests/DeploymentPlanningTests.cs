using FourOpen.Agent.Worker;
using FourOpen.Communication;
using FourOpen.Orchestrator.Host.Infrastructure;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed partial class AgentTests
{
    [Fact]
    public async Task EuropeAddsOnlyTheSecondMapAndNeverDispatchesItToWorldNode()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var clock = new Clock();
            var actor = new Operator(Guid.NewGuid(), 1, Guid.NewGuid());
            var pins = new Dictionary<string, string> { ["alpha"] = new('A', 64), ["beta"] = new('B', 64) };
            var pilot = Pilot();
            var set = pilot.Sets["pilot"];
            set["world"] = new(Pause, "World", ["alpha"]);
            set["map-one"] = new(Pause, "Map", ["alpha"]);
            set["map-two"] = new(Pause, "Map", ["beta"]);
            using var fleet = new Fleet(dir.FullName, pilot, pins, clock);
            Inventory OpenNode(string name)
            {
                var hello = new Handshake(2, name, "lab", "eu", Guid.NewGuid(), Guid.NewGuid());
                var session = fleet.Open(hello, name, pins[name]);
                return new(name, hello.Boot, session.Id, 0, hello.Journal, []);
            }
            var frames = pins.Keys.ToDictionary(n => n, OpenNode);
            Task<Work?> Report(string node, params Reading[] samples)
            {
                var old = frames[node];
                frames[node] = old with { Sequence = old.Sequence + 1, Services = samples };
                return fleet.Report(node, frames[node], (op, _) => Task.FromResult(op == actor));
            }
            Reading Finish(string name, Work? work)
            {
                var step = Assert.IsType<Work>(work).Step;
                Assert.Equal(name, step.Target.Name);
                var sample = new Reading(name, name + "-id", "boot", step.Digest, true, true, Image: Pause);
                fleet.Complete(step.Target.Node, new(step.OperationId, step.StepId, "Succeeded", sample));
                return sample;
            }
            await Report("alpha");
            await Report("beta");
            var first = Document().Split("  services:")[0] + """
                  groups:
                    - id: 1
                      world: {name: world, node: alpha, serverId: 1, state: Running}
                      maps:
                        - {name: map-one, node: alpha, serverId: 1, state: Running, configuration: {channels: [1, 2]}}
                """;
            fleet.Apply(actor, fleet.Plan(actor, first).Hash, false);
            var world = Finish("world", await Report("alpha"));
            var one = Finish("map-one", await Report("alpha", world));
            await Report("alpha", world, one);
            var second = first.Replace("baseRevision: 0", "baseRevision: 1") +
                "\n        - {name: map-two, node: beta, serverId: 2, state: Running, configuration: {channels: [3, 4]}}";
            var preview = fleet.Plan(actor, second);
            Assert.Equal("map-two", Assert.Single(preview.Changes).Target.Name);
            Assert.Throws<InvalidDataException>(() => fleet.Apply(actor with { Id = Guid.NewGuid() }, preview.Hash, false));
            fleet.Apply(actor, preview.Hash, false);
            Assert.Null(await Report("alpha", world, one));
            clock.Millis += 11000;
            Assert.Null(await Report("beta"));
            await Report("alpha", world, one);
            var two = Finish("map-two", await Report("beta"));
            await Report("beta", two);
            world = world with { Metrics = new(2, Maps: [new(2, 5, 147, [3, 4])]) };
            await Report("alpha", world, one);
            var view = System.Text.Json.JsonSerializer.Serialize(fleet.Status());
            Assert.Contains("ChannelsReported", view);
            Assert.Contains("Missing", view);
            var export = fleet.Export(null);
            var desired = Manifest.Read(export).Resolve(pilot);
            Assert.Equal(new byte[] { 3, 4 }, desired.Single(t => t.Name == "map-two").Channels);
            Assert.Empty(fleet.Plan(actor, export).Changes);
            var rollback = fleet.Plan(actor, fleet.Export(1));
            Assert.Equal("Remove", Assert.Single(rollback.Changes).Action);
            clock.Millis += 121000;
            Assert.Throws<InvalidDataException>(() => fleet.Apply(actor, rollback.Hash, false));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task UnknownContainersAndLostJournalCannotBecomeNewOperations()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var pin = new string('A', 64);
            var actor = new Operator(Guid.NewGuid(), 1, Guid.NewGuid());
            using var fleet = new Fleet(dir.FullName, Pilot(), new() { ["alpha"] = pin }, TimeProvider.System);
            var hello = new Handshake(2, "alpha", "lab", "eu", Guid.NewGuid(), Guid.NewGuid());
            var session = fleet.Open(hello, "one", pin);
            var frame = new Inventory("alpha", hello.Boot, session.Id, 1, hello.Journal,
                [new("patch", "foreign", "boot", "fake", true, false)]);
            await fleet.Report("one", frame, (_, _) => Task.FromResult(true));
            Assert.Throws<InvalidDataException>(() => fleet.Plan(actor, Document()));
            var journal = new PatchJournal(dir.FullName, "lab", Guid.NewGuid(), TimeProvider.System);
            var t = Manifest.Read(Document()).Resolve(Pilot()).Single();
            var step = new ActionStep(Guid.NewGuid(), Guid.NewGuid(), 1, "Create", t, "digest", null, null,
                DateTimeOffset.UtcNow.AddMinutes(2));
            Task<StepResult> Fail(ActionStep action) => throw new IOException("Unexpected disconnect");
            Assert.Equal("Unknown", (await journal.Execute(new(step, true), Fail)).Outcome);
            await Assert.ThrowsAsync<IOException>(() => journal.Execute(new(step, false), Fail));
            Assert.Equal("Unknown", (await journal.Execute(new(step, false), Fail)).Outcome);
            Assert.Equal("Unknown", (await journal.Execute(new(step with { Action = "Remove" }, false), Fail)).Outcome);
        }
        finally { dir.Delete(true); }
    }
}
