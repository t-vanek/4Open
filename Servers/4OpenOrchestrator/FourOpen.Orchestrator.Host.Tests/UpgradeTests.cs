using System.Text.Json;
using FourOpen.Communication;
using FourOpen.Orchestrator.Host.Infrastructure;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed partial class AgentTests
{
    [Theory]
    [InlineData("failed", "Failed")]
    [InlineData("digest", "Unknown")]
    [InlineData("disconnected", "Pending")]
    [InlineData("changed", "Stale")]
    [InlineData("wrong-recovery", "Unknown")]
    [InlineData("ready", "Issued")]
    public async Task AllNodesPrepareBeforeFirstReplacement(string scenario, string expected)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var catalog = Pilot();
            var stable = catalog.Sets["pilot"];
            stable["patch"] = stable["patch"] with { DataSchema = "one" };
            stable["login"] = new(Pause, "Login", ["beta"], DataSchema: "one");
            catalog.Sets["update"] = stable.ToDictionary(p => p.Key, p => p.Value with { RollbackTo = ["pilot"] });
            var pins = new Dictionary<string, string> { ["alpha"] = new('A', 64), ["beta"] = new('B', 64) };
            var actor = new Operator(Guid.NewGuid(), 1, Guid.NewGuid());
            var clock = new Clock();
            var first = Document() + "\n    - {name: login, node: beta, type: Login, state: Running}";
            Guid initial, operation;
            using (var fleet = new Fleet(dir.FullName, catalog, pins, clock))
            {
                var frames = new Dictionary<string, Inventory>();
                Task<Work?> Report(string node, params Reading[] services)
                {
                    var f = frames[node];
                    frames[node] = f with { Sequence = f.Sequence + 1, Services = services };
                    return fleet.Report(node, frames[node], (op, _) => Task.FromResult(op == actor));
                }
                foreach (var node in pins.Keys)
                {
                    var hello = new Handshake(2, node, "lab", "eu", Guid.NewGuid(), Guid.NewGuid());
                    var session = fleet.Open(hello, node, pins[node]);
                    frames[node] = new(node, hello.Boot, session.Id, 0, hello.Journal, []);
                    await Report(node);
                }
                initial = fleet.Apply(actor, fleet.Plan(actor, first).Hash, false);
                var originals = new Dictionary<string, Reading>();
                foreach (var node in pins.Keys)
                {
                    var create = Assert.IsType<Work>(await Report(node)).Step;
                    Assert.Equal("Create", create.Action);
                    var sample = originals[node] = new(create.Target.Name, node, "gen", create.Digest, true, true, Image: Pause);
                    fleet.Complete(node, new(initial, create.StepId, "Succeeded", sample));
                    await Report(node, sample);
                }

                var next = first.Replace("baseRevision: 0", "baseRevision: 1").Replace("packageSet: pilot", "packageSet: update");
                catalog.Sets["incompatible"] = stable.ToDictionary(p => p.Key, p => p.Value with { DataSchema = "two" });
                Assert.Throws<InvalidDataException>(() => fleet.Plan(actor, next.Replace("update", "incompatible")));
                var preview = fleet.Plan(actor, next);
                Assert.All(preview.Changes, c => Assert.Equal("pilot", c.Restore?.PackageSet));
                operation = fleet.Apply(actor, preview.Hash, false);
                var a = originals["alpha"];
                var b = originals["beta"];
                var prep = Assert.IsType<Work>(await Report("alpha", a)).Step;
                Assert.Equal("Prepare", prep.Action);
                fleet.Complete("alpha", new(operation, prep.StepId, "Succeeded", a, prep.Digest));
                Assert.Null(await Report("alpha", a));
                var second = Assert.IsType<Work>(await Report("beta", b)).Step;
                Assert.Equal("Prepare", second.Action);
                Assert.Null(await Report("alpha", a));
                fleet.Complete("beta", new(operation, second.StepId, scenario == "failed" ? "Failed" : "Succeeded",
                    b, scenario == "digest" ? "wrong" : second.Digest));
                Assert.Null(await Report("alpha", a));
                if (scenario == "disconnected") fleet.Close("beta");
                else await Report("beta", scenario == "changed" ? b with { Generation = "other" } : b);
                var work = await Report("alpha", a);
                if (scenario is "ready" or "wrong-recovery")
                {
                    var replace = Assert.IsType<Work>(work).Step;
                    Assert.Equal("Replace", replace.Action);
                    Assert.True(replace.Prepared);
                    if (scenario == "wrong-recovery")
                        fleet.Complete("alpha", new(operation, replace.StepId, "RolledBack", a with { Id = "other", Generation = "new" }));
                }
                else Assert.Null(work);
            }
            using var reopened = new Fleet(dir.FullName, catalog, pins, clock);
            string StatusOf(Guid id) => JsonSerializer.SerializeToElement(reopened.Operation(id)).GetProperty("Status").GetString()!;
            Assert.Equal("Succeeded", StatusOf(initial));
            Assert.Equal(expected, StatusOf(operation));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void RollbackRequiresApprovalAndMatchingDataAndIdentity()
    {
        var catalog = Pilot();
        var stable = catalog.Sets["pilot"]["patch"] = new(Pause, "Patch", ["alpha"], DataVolume: "data", DataSchema: "one");
        var previous = Assert.Single(Manifest.Read(Document()).Resolve(catalog));
        var actual = new Reading("patch", "id", "boot", previous.Digest(stable), true, true, Image: Pause);
        var next = previous with { PackageSet = "new" };
        var update = stable with { RollbackTo = ["pilot"] };
        catalog.Sets["new"] = new() { ["patch"] = update };
        Assert.True(catalog.CanRestore(next, previous, actual));
        Assert.False(catalog.CanRestore(next, previous, actual with { Digest = "foreign" }));
        Assert.False(catalog.CanRestore(next, previous, actual with { Health = "unhealthy" }));
        Assert.False(catalog.CanRestore(next, previous, actual with { Managed = false }));
        foreach (var option in new[] { stable, update with { RollbackTo = ["other"] }, update with { DataSchema = "two" },
            update with { DataVolume = "different" } })
        {
            catalog.Sets["new"]["patch"] = option;
            Assert.False(catalog.CanRestore(next, previous, actual));
        }
        catalog.Sets["new"]["patch"] = update with { DataSchema = null };
        Assert.Throws<InvalidDataException>(() => catalog.Resolve(next));
    }
}
