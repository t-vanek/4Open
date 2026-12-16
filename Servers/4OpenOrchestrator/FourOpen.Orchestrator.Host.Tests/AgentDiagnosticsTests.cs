using FourOpen.Admin.Client;
using FourOpen.Agent.Contracts;
using FourOpen.Orchestrator.Contracts.V2;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed class AgentDiagnosticsTests
{
    internal static async Task Desktop(IDbContextFactory<ControlDb> factory, AgentOptions node, AgentSessions registry,
        AdminSessionV2 alice, AdminSessionV2 bob, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var pin = new string('B', 64);
        await registry.Register(db, pin);
        registry.Update(await db.AgentBindings.SingleAsync(r => r.EnvironmentId == node.EnvironmentId, token), true);
        var session = registry.Open(new(1, node.EnvironmentId, node.NodeId, Guid.NewGuid(), "0.5.0")
            { JournalId = Guid.NewGuid() }, Guid.NewGuid(), "desktop-test", pin, DateTimeOffset.MaxValue, () => { });
        void Report(long sequence) => registry.Report("desktop-test", new(session.SessionId, 1, sequence,
            [new(AgentProtocol.Patch, ObservedState.Running, Guid.NewGuid(), 0)]) { Journal = JournalHealth.Readable });
        Assert.True(alice.SupportsAgentDiagnostics && bob.SupportsAgentDiagnostics);
        Report(1);
        var page = await bob.GetAgentDiagnosticsAsync(new(Guid.NewGuid()), token);
        Assert.True(bob.SupportsInstance);
        var instance = await bob.GetInstanceAsync(token);
        Assert.Equal(node.NodeId, instance.Instance.InstanceId);
        Assert.Null(instance.Infrastructure);
        Assert.Empty(page.History);
        Assert.Equal(AgentJournalStatus.Readable, page.Journal);
        Assert.Equal(node.NodeId, page.Node.NodeId);
        Assert.Equal("0.5.0", page.Version);
        var request = new AgentProbeRequest(Guid.NewGuid(), Guid.NewGuid(), node.NodeId, page.BindingRevision);
        Assert.Equal("Forbidden", (await Assert.ThrowsAsync<ControlException>(() => bob.RequestAgentProbeAsync(request, token))).Code);
        Assert.Equal("TargetChanged", (await Assert.ThrowsAsync<ControlException>(() => alice.RequestAgentProbeAsync(
            request with { RequestId = Guid.NewGuid(), BindingRevision = 2 }, token))).Code);
        Report(2);
        var probe = await alice.RequestAgentProbeAsync(request, token);
        Assert.Equal("Queued", probe.Status);
        Assert.Equal("Busy", (await Assert.ThrowsAsync<ControlException>(() => alice.RequestAgentProbeAsync(
            request with { RequestId = Guid.NewGuid(), OperationId = Guid.NewGuid() }, token))).Code);
        registry.Close("desktop-test");
        Assert.Equal(probe, await alice.RequestAgentProbeAsync(request with { RequestId = Guid.NewGuid() }, token));
        var after = await bob.GetAgentDiagnosticsAsync(new(Guid.NewGuid(), request.OperationId), token);
        Assert.Equal(AgentLink.Offline, after.Node.Link);
        Assert.True(after.Pending);
        Assert.Equal(probe, Assert.Single(after.History));
        Assert.Equal(probe, after.Match);
        Assert.Single(await db.Audit.Where(a => a.Action == "Agent.Probe" && a.OperationId == request.OperationId &&
            a.OperatorId == alice.OperatorId).ToListAsync(token));
    }

    [Fact]
    public void ReadRequiresGroupZeroAndAnExplicitGrant()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var policy = new AccessPolicy(config);
        var op = new Operator(Guid.NewGuid(), 1, Guid.NewGuid());
        Assert.True(policy.CanReadAgent(op) && policy.Can(op, AccessPolicy.AgentProbe));
        Assert.True(policy.CanReadAgent(op with { Role = 3 }));
        Assert.False(policy.Can(op with { Role = 3 }, AccessPolicy.AgentProbe));
        Assert.False(policy.CanReadAgent(op with { Role = 7 }));
        config["ServiceGroups:Roles:1"] = "1,2";
        Assert.False(policy.CanReadAgent(op));
        config["ServiceGroups:Roles:1"] = "0,1";
        Assert.True(policy.CanReadAgent(op));
        config["Permissions:1"] = "services.read,agents.probe";
        Assert.False(policy.CanReadAgent(op));
    }

    [Fact]
    public async Task HistoryIsBoundedAndJournalReplacementBlocksNewRequests()
    {
        await using var db = new ControlDb(new DbContextOptionsBuilder<ControlDb>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await Upgrade.Initialize(db);
        var node = new AgentOptions { EnvironmentId = "test", NodeId = Guid.NewGuid(), NodeName = "P01" };
        var registry = new AgentSessions(node, TimeProvider.System);
        var probes = new AgentProbes(node, registry, TimeProvider.System);
        var pin = new string('A', 64);
        await registry.Register(db, pin);
        registry.Update(await db.AgentBindings.SingleAsync(), true);
        var oldest = Guid.NewGuid();
        var other = Guid.NewGuid();
        for (int i = 0; i < 24; i++)
            db.AgentProbes.Add(new AgentProbe { OperationId = i == 0 ? oldest : i == 23 ? other : Guid.NewGuid(),
                StepId = Guid.NewGuid(), EnvironmentId = node.EnvironmentId, NodeId = i == 23 ? Guid.NewGuid() : node.NodeId,
                JournalId = Guid.NewGuid(), BindingRevision = 1, Status = ProbeStatus.Observed, StartByUtcMs = i });
        await db.SaveChangesAsync();
        var session = registry.Open(new(1, node.EnvironmentId, node.NodeId, Guid.NewGuid(), "0.4.1")
            { JournalId = Guid.NewGuid() }, Guid.NewGuid(), "test", pin, DateTimeOffset.MaxValue, () => {});
        registry.Report("test", new(session.SessionId, 1, 1, [new(AgentProtocol.Patch, ObservedState.Unknown, null, 0)]));
        var page = await probes.Describe(db, oldest, default);
        Assert.Equal(AgentJournalStatus.Changed, page.Journal);
        Assert.Equal(20, page.History.Length);
        Assert.Equal(oldest, page.Match!.OperationId);
        Assert.DoesNotContain(page.History, r => r.OperationId == other || r.OperationId == oldest);
        Assert.Null((await probes.Describe(db, other, default)).Match);
        var request = new AgentProbeRequest(Guid.NewGuid(), Guid.NewGuid(), node.NodeId, 1);
        Assert.Equal("JournalChanged", (await probes.Submit(db, request, Guid.NewGuid(), default)).Error!.Code);
    }
}
