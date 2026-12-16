using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Client.Tests;

public sealed class InstanceReaderTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private static readonly AgentTarget Target = new("test", Guid.NewGuid(), 1281);
    private static InstanceSnapshot Sample => new(
        new(Target.NodeId, "test", "Lab", 1, []),
        new(1281, Target.NodeId, "Lab", AgentLink.Live, AgentProcess.Unknown, Now),
        "0.5.4", null, Now, new(Now, Now.AddSeconds(5), "Linux", "6.1", "X64", true, 4,
            500, null, null, null, 123, 0, null, null));

    [Fact]
    public void FreshPartialReadingsAndZeroFreeSpaceRemainDistinctFromUnavailableMetrics()
    {
        var result = AdminSessionV2.ValidateInstance(Sample, Target, Now);
        Assert.Equal(0L, result.Infrastructure!.FreeVolumeBytes);
        Assert.Null(result.Infrastructure.CpuPercent);
        Assert.Null(AdminSessionV2.ValidateInstance(result, Target, Now.AddSeconds(5)).Infrastructure);
        var offline = result with { Agent = result.Agent with { Link = AgentLink.Offline } };
        Assert.Null(AdminSessionV2.ValidateInstance(offline, Target, Now).Infrastructure);
        Assert.Equal(Target.NodeId, AdminSessionV2.ValidateInstance(offline, Target, Now).Instance.InstanceId);
    }

    [Fact]
    public void OtherInstancesOrEnvironmentsAreNeverAccepted()
    {
        foreach (var target in new[] { Target with { NodeId = Guid.NewGuid() }, Target with { EnvironmentId = "other" },
            Target with { ServiceId = 1282 } })
            Assert.Equal("TargetChanged", Assert.Throws<ControlException>(() =>
                AdminSessionV2.ValidateInstance(Sample, target, Now)).Code);
        var invalid = Sample with { Agent = Sample.Agent with { NodeId = Guid.NewGuid() } };
        Assert.Throws<ControlException>(() => AdminSessionV2.ValidateInstance(invalid, null, Now));
    }
}
