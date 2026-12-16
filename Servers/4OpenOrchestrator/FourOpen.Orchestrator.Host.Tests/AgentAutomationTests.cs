using FourOpen.Admin.Client;
using FourOpen.Agent.Contracts;
using FourOpen.Orchestrator.Contracts.V2;
using ServiceSample = FourOpen.Orchestrator.Contracts.V2.ServiceSample;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed partial class AgentTests
{
    private static async Task CheckAutomation(AdminSessionV2 client, ActionDocker engine, IConfiguration config,
        ControlDb db, Guid actor, CancellationToken ct)
    {
        var world = AgentProtocol.Address(1, 3, 1);
        var map = AgentProtocol.Address(1, 4, 2);
        Service Item(uint id) => client.State.Services.Single(s => s.Id == id);
        async Task Until(Func<bool> ready, string condition)
        {
            var limit = DateTime.UtcNow.AddSeconds(35);
            while (!ready())
            {
                Assert.True(DateTime.UtcNow < limit, $"{condition}. World: {Item(world).Automation}, Map: {Item(map).Automation}");
                await Task.Delay(150, ct);
            }
        }
        async Task Set(uint id, string action, bool enabled)
        {
            var before = Item(id).Automation!;
            var plan = await client.PreviewServiceActionAsync(new(Guid.NewGuid(), id, action, enabled), ct);
            Assert.Equal(before.Version, plan.Automation!.Version);
            Assert.Empty(plan.PlannedSteps);
            var confirm = new ConfirmServiceAction(Guid.NewGuid(), Guid.NewGuid(), plan.PlanId);
            var receipt = await client.ExecuteServiceActionAsync(confirm, ct);
            Assert.Equal("Applied", receipt.State);
            Assert.Equal(receipt, await client.ExecuteServiceActionAsync(confirm with { RequestId = Guid.NewGuid() }, ct));
            var report = await client.GetServiceActionReportAsync(receipt.OperationId, ct);
            Assert.Equal(action, Assert.Single(report.Steps).Effect);
            Assert.Equal(enabled, report.Plan.Enabled);
            await Until(() => Item(id).Automation is { } current && before.Version != current.Version &&
                (action == "Maintenance" ? current.Maintenance : current.Recovery) == enabled, action);
        }

        await Until(() => client.ReadMonitoring().Source == MonitoringSource.Live &&
            Item(world).Automation != null && Item(map).Automation != null, "initial state");
        Assert.Contains("agents.automation", client.Permissions);
        Assert.Equal("WorldUnavailable", (await Assert.ThrowsAsync<ControlException>(() =>
            client.PreviewServiceActionAsync(new(Guid.NewGuid(), map, "Start"), ct))).Code);
        await Set(world, "Maintenance", true);
        // Reject a preview that was superseded outside this operator connection.
        var stale = await client.PreviewServiceActionAsync(new(Guid.NewGuid(), world, "Recovery", true), ct);
        var original = stale.Automation!.Version;
        var persisted = await db.AgentPolicies.SingleAsync(p => p.Version == original, ct);
        persisted.Version = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
        Assert.Equal("TargetChanged", (await Assert.ThrowsAsync<ControlException>(() =>
            client.ExecuteServiceActionAsync(new(Guid.NewGuid(), Guid.NewGuid(), stale.PlanId), ct))).Code);
        await Until(() => Item(world).Automation?.Version == persisted.Version, "changed policy");
        await Set(world, "Recovery", true);
        await Set(map, "Recovery", true);
        await Until(() => Item(map).Automation?.Hold == "World", "dependency");
        Assert.Empty(engine.Calls);
        await Set(world, "Maintenance", false);
        await Until(() => Item(map).StatusCode == 4 && Item(world).StatusCode == 4, "ordered start");
        Assert.Equal(new[] { "world-start", "start" }, engine.Calls);

        var history = await client.ListMyServiceActionsAsync(new(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(-4),
            DateTimeOffset.UtcNow.AddMinutes(1), map, "AutoRecovery"), ct);
        var auto = Assert.Single(history.Items);
        Assert.Equal("AutoRecovery", auto.Action);
        Assert.True((await client.GetServiceActionReportAsync(auto.OperationId, ct)).Plan.Automatic);
        var grants = config["Permissions:1"]!;
        config["Permissions:1"] = grants.Replace(",agents.automation", "");
        engine.CrashMap();
        await Until(() => Item(map).StatusCode == 1 && Item(map).Automation?.Hold == "Authorization", "revoked grant");
        Assert.Equal("Forbidden", (await Assert.ThrowsAsync<ControlException>(() =>
            client.PreviewServiceActionAsync(new(Guid.NewGuid(), map, "Maintenance", true), ct))).Code);
        Assert.Equal(2, engine.Calls.Count);
        config["Permissions:1"] = grants;
        await Until(() => Item(map).StatusCode == 4, "recovery after crash");
        var stop = await client.PreviewServiceActionAsync(new(Guid.NewGuid(), map, "Stop"), ct);
        Assert.True(stop.Automation!.Recovery);
        var operation = await client.ExecuteServiceActionAsync(new(Guid.NewGuid(), Guid.NewGuid(), stop.PlanId), ct);
        await Until(() => Item(map).StatusCode == 1 && Item(map).Automation?.Recovery == false, "intentional stop");
        Assert.Equal("Applied", (await client.GetOperationAsync(operation.OperationId, ct)).State);
        Assert.Equal(new[] { "world-start", "start", "start", "stop?t=-1" }, engine.Calls);
        var policies = await db.AgentPolicies.AsNoTracking().Where(p => p.NodeId == client.ControlTarget!.NodeId).ToArrayAsync(ct);
        Assert.Equal(2, policies.Length);
        Assert.All(policies, p => Assert.Equal(actor, p.OperatorId));
        Assert.False(policies.Single(p => p.RegisteredId == Item(map).Binding!.RegisteredId).Recovery);
        Assert.Equal(3, await db.AgentOperations.CountAsync(o => o.Action == "AutoRecovery" && o.State == "Applied", ct));
    }

    [Fact]
    public void StoppedProcessNeedsRepeatedReportsWithUnchangedIdentityAndNoGap()
    {
        var observer = new StoppedObservations();
        var id = Guid.NewGuid();
        var session = Guid.NewGuid();
        var process = Guid.NewGuid();
        var policy = Guid.NewGuid();
        bool At(int seconds) => observer.Stable(id, session, process, policy, DateTimeOffset.UnixEpoch.AddSeconds(seconds));
        Assert.False(At(0));
        Assert.False(At(0));
        Assert.False(At(6));
        Assert.False(At(10));
        Assert.True(At(12));
        process = Guid.NewGuid();
        Assert.False(At(13));
        session = Guid.NewGuid();
        Assert.False(At(17));
        policy = Guid.NewGuid();
        Assert.False(At(20));
        observer.ForgetExcept([]);
        Assert.False(At(24));
    }

    [Fact]
    public void RecoveryBudgetSurvivesRestartsAndAuthorityIsPinnedToTheOriginalRegistration()
    {
        var actor = new Operator(Guid.NewGuid(), 1, Guid.NewGuid());
        var rule = new AgentServicePolicy { OperatorId = actor.Id, Role = actor.Role, Stamp = actor.Stamp,
            JournalId = Guid.NewGuid(), BindingRevision = 1, InventoryRevision = 3, Recovery = true };
        Assert.True(AgentControls.MatchesAuthority(rule, actor, rule.JournalId, 1, 3));
        Assert.False(AgentControls.MatchesAuthority(rule, actor with { Stamp = Guid.NewGuid() }, rule.JournalId, 1, 3));
        Assert.False(AgentControls.MatchesAuthority(rule, actor, Guid.NewGuid(), 1, 3));
        Assert.False(AgentControls.MatchesAuthority(rule, actor, rule.JournalId, 2, 3));
        Assert.False(AgentControls.MatchesAuthority(rule, actor, rule.JournalId, 1, 4));
        rule.Maintenance = true;
        Assert.False(AgentControls.MatchesAuthority(rule, actor, rule.JournalId, 1, 3));
        long now = 1_000_000;
        foreach (var delay in new[] { 15, 60, 600, 15 })
        {
            AgentControls.RecordAttempt(rule, now);
            Assert.Equal(now + delay * 1000, rule.RetryMs);
            now = rule.RetryMs;
        }
    }

    [Fact]
    public void ConfiguredWorldNeedsFreshCtResponseFromCurrentConnection()
    {
        var now = DateTimeOffset.UtcNow;
        var world = new Service(1, 1, 3, 1, 0, "World", 4, "Connected")
            { LinkGeneration = 2, Binding = ServiceBinding.Remote(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()) };
        var map = new Service(2, 1, 4, 1, 0, "Map", 1, "Disconnected");
        var sample = new ServiceSample(1, now, 0, 0, 0, 0, null, 0, 0, null) { LinkGeneration = 2 };
        bool Ready(Service source, ServiceSample reading) => AgentControls.ReadyWorld(
            new(new(Guid.NewGuid(), 1), new(false, 0), [], [], [], [source, map],
                new(Guid.NewGuid(), 1, [reading], [])), map, now, out _);
        Assert.True(Ready(world, sample));
        Assert.False(Ready(world, sample with { ReceivedAt = now.AddSeconds(-6) }));
        Assert.False(Ready(world, sample with { LinkGeneration = 1 }));
        Assert.False(Ready(world with { GroupId = 2 }, sample));
        Assert.False(Ready(world with { StatusCode = 1 }, sample));
        Assert.False(Ready(world with { LinkState = "Disconnected" }, sample));
        Assert.True(Ready(world with { LinkState = "NotConfigured" }, sample));
    }
}
