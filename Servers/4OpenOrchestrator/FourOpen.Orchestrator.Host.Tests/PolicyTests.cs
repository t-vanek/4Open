using Microsoft.Extensions.Configuration;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed class PolicyTests
{
    [Theory]
    [InlineData(1, true, true, true)]
    [InlineData(2, false, true, true)]
    [InlineData(3, false, false, true)]
    [InlineData(4, false, false, true)]
    [InlineData(5, false, false, false)]
    [InlineData(6, false, false, false)]
    [InlineData(7, false, false, false)]
    public void RolesRetainTheirMaximumAccess(int role, bool audit, bool versions, bool control)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var policy = new AccessPolicy(config);
        var actor = new Operator(Guid.NewGuid(), role, Guid.NewGuid());
        Assert.True(policy.Can(actor, AccessPolicy.Read));
        Assert.Equal(role == 1, policy.Can(actor, AccessPolicy.Search));
        Assert.Equal(role == 1, policy.Can(actor, AccessPolicy.AnnounceAll));
        Assert.Equal(role <= 5, policy.Can(actor, AccessPolicy.Announce));
        Assert.Equal(role <= 5, policy.Can(actor, AccessPolicy.GameOperations));
        config[$"GameGroups:Roles:{role}"] = "1, 2";
        config[$"GameGroups:Operators:{actor.Id:D}"] = "2,3";
        Assert.False(policy.InGroup(actor, 0));
        Assert.False(policy.InGroup(actor, 1));
        Assert.True(policy.InGroup(actor, 2));
        Assert.False(policy.InGroup(actor, 3));
        Assert.Equal(audit, policy.Can(actor, AccessPolicy.Audit));
        Assert.Equal(versions, policy.Can(actor, AccessPolicy.Versions));
        Assert.Equal(control, policy.Can(actor, AccessPolicy.AutoStart));
        Assert.Equal(control, policy.Can(actor, AccessPolicy.Operations));
        Assert.Equal(control, policy.Can(actor, AccessPolicy.ForService("Stop")));
        Assert.False(policy.Can(actor, AccessPolicy.ForService("Restart")));
        config[$"Permissions:{role}"] = "services.read,services.start,audit.read,unknown";
        Assert.Equal(audit, policy.Can(actor, AccessPolicy.Audit));
        Assert.Equal(control, policy.Can(actor, AccessPolicy.Start));
        Assert.False(policy.Can(actor, AccessPolicy.Stop));
        Assert.False(policy.Can(actor, "unknown"));
        config[$"Permissions:{role}"] = "services.start";
        Assert.False(policy.Can(actor, AccessPolicy.Start));
    }
}
