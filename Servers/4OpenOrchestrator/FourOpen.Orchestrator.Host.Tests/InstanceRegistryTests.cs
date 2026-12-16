using FourOpen.Orchestrator.Contracts.V2;
using Microsoft.EntityFrameworkCore;
using static FourOpen.Orchestrator.Contracts.V2.InstanceServiceKind;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed class InstanceRegistryTests
{
    private static AgentOptions Node() => new()
    {
        NodeId = Guid.NewGuid(), NodeName = "Praha", EnvironmentId = "lab",
        Services = [new(Map, 1, 2), new(Login, 0, 1), new(Patch, 0, 1), new(TLog, 0, 1),
            new(World, 1, 2), new(Map, 1, 1), new(World, 2, 1), new(Map, 2, 1)]
    };

    private static async Task<ControlDb> Open()
    {
        var db = new ControlDb(new DbContextOptionsBuilder<ControlDb>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await Upgrade.Initialize(db);
        return db;
    }

    [Fact]
    public void InvalidInventoriesFailBeforeRegistration()
    {
        var node = Node();
        InstanceRegistry.Validate(node);
        var original = node.Services!;
        foreach (var invalid in new InstanceServiceOptions[][]
        {
            [], [new(Login, 0, 1)], [new(Patch, 0, 2)], [..original, new(Patch, 0, 2)],
            [..original, new(Login, 1, 1)], [..original, new(TLog, 0, 0)], [..original, new(World, 0, 3)],
            [..original, new(Map, 3, 1)], [..original, new(World, 1, 1)], [..original, new(Map, 1, 2)],
            [..original, new((InstanceServiceKind)9, 0, 1)], [..original, new(Login, 0, 2) { Name = "bad\nname" }]
        })
        {
            node.Services = invalid;
            Assert.Throws<InvalidOperationException>(() => InstanceRegistry.Validate(node));
        }
    }

    [Fact]
    public async Task LegacyApprovalAndJournalSurviveRepeatedUpgrade()
    {
        await using var db = await Open();
        var node = Node();
        node.Services = null;
        var journal = Guid.NewGuid();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE AgentInstanceServices");
        await db.Database.ExecuteSqlRawAsync("DROP TABLE AgentInstances");
        db.AgentBindings.Add(new() { NodeId = node.NodeId, ServiceId = 1281, EnvironmentId = "lab",
            PinnedJournalId = journal, Revision = 8, Fingerprint = new string('A', 64) });
        await db.SaveChangesAsync();
        for (int i = 0; i < 2; i++)
        {
            db.ChangeTracker.Clear();
            await Upgrade.Initialize(db);
            await InstanceRegistry.Synchronize(db, node);
        }
        var state = await InstanceRegistry.Read(db, node, default);
        Assert.Equal(1, state!.Revision);
        Assert.Equal(Patch, Assert.Single(state.Services).Kind);
        var approval = await db.AgentBindings.AsNoTracking().SingleAsync();
        Assert.Equal(journal, approval.PinnedJournalId);
        Assert.Equal(8, approval.Revision);
        Assert.Equal(new string('A', 64), approval.Fingerprint);
    }

    [Fact]
    public async Task InventoryPersistsAcrossReopenReorderingRenameAndRemoval()
    {
        var path = Path.GetTempFileName();
        try
        {
            var options = new DbContextOptionsBuilder<ControlDb>().UseSqlite($"Data Source={path};Pooling=False").Options;
            var node = Node();
            InstanceInventory initial;
            await using (var db = new ControlDb(options))
            {
                await Upgrade.Initialize(db);
                await InstanceRegistry.Synchronize(db, node);
                initial = (await InstanceRegistry.Read(db, node, default))!;
                Assert.Equal(8, initial.Services.Length);
                Assert.Equal(8, initial.Services.Select(s => s.Id).Distinct().Count());
                Assert.Equal(Patch, Assert.Single(initial.Services, s => s.MonitoringSupported).Kind);
                foreach (var map in initial.Services.Where(s => s.Kind == Map))
                    Assert.Equal(initial.Services.Single(s => s.Kind == World && s.Group == map.Group).Id, map.WorldId);
            }
            await using var reopened = new ControlDb(options);
            var all = node.Services!.Reverse().ToArray();
            node.Services = all;
            await InstanceRegistry.Synchronize(reopened, node);
            Assert.Equal(1, (await InstanceRegistry.Read(reopened, node, default))!.Revision);
            node.NodeName = "Praha-02";
            node.Services = all.Where(s => s.Kind != Map).ToArray();
            await InstanceRegistry.Synchronize(reopened, node);
            var reduced = await InstanceRegistry.Read(reopened, node, default);
            Assert.Equal(2, reduced!.Revision);
            Assert.Equal("Praha-02", reduced.Name);
            Assert.Equal(5, reduced.Services.Length);
            node.Services = all;
            await InstanceRegistry.Synchronize(reopened, node);
            var restored = await InstanceRegistry.Read(reopened, node, default);
            Assert.Equal(initial.Services, restored!.Services);
            Assert.Equal(3, restored.Revision);
            Assert.Equal(3, await reopened.Audit.CountAsync(x => x.Action == "Instance.Inventory"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task RevocationDoesNotAllowReassignmentOrCertificateSharing()
    {
        await using var db = await Open();
        var a = Node();
        var b = new AgentOptions { NodeId = Guid.NewGuid(), NodeName = "Brno", EnvironmentId = "lab", PatchServerId = 2 };
        var first = new AgentSessions(a, TimeProvider.System);
        var second = new AgentSessions(b, TimeProvider.System);
        var pin = new string('A', 64);
        await first.Register(db, pin);
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.Register(db, pin));
        await second.Register(db, new string('B', 64));
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.Rotate(db, new string('B', 64), pin));
        await first.Register(db, null);
        var replacement = Node();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new AgentSessions(replacement, TimeProvider.System).Register(db, pin));
        await Assert.ThrowsAsync<InvalidOperationException>(() => InstanceRegistry.Synchronize(db, replacement));
        a.EnvironmentId = "other";
        await Assert.ThrowsAsync<InvalidOperationException>(() => InstanceRegistry.Synchronize(db, a));
        Assert.Equal(2, await db.Instances.CountAsync());
    }

    [Fact]
    public async Task FailedWorldReassignmentRollsBackTheWholeFleet()
    {
        await using var db = await Open();
        var original = Node();
        await InstanceRegistry.Synchronize(db, original);
        var changes = new AgentOptions { EnvironmentId = "lab", Nodes =
        [
            new(Guid.NewGuid(), "New", 2),
            new(original.NodeId, "Renamed", 1) { Services = [new(Patch, 0, 1), new(World, 1, 1), new(Map, 1, 2)] }
        ] };
        await Assert.ThrowsAsync<InvalidOperationException>(() => InstanceRegistry.Synchronize(db, changes));
        db.ChangeTracker.Clear();
        var persisted = await db.Instances.SingleAsync();
        Assert.Equal(original.NodeName, persisted.Name);
        Assert.Equal(1, persisted.Revision);
        Assert.Single(await db.Audit.Where(a => a.Action == "Instance.Inventory").ToListAsync());
    }
}
