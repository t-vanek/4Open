using FourOpen.Orchestrator.Contracts.V2;
using Sample = FourOpen.Orchestrator.Contracts.V2.ServiceSample;

namespace FourOpen.Admin.Client.Tests;

public sealed class ServiceReadinessTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeSeconds(1800000000);
    private readonly Guid _epoch = Guid.NewGuid(), _node = Guid.NewGuid(), _id = Guid.NewGuid(),
        _old = Guid.NewGuid(), _new = Guid.NewGuid();

    private Service Item(uint id, InstanceServiceKind kind, byte number = 1) =>
        new(id, 1, (byte)kind, number, 0, $"{kind} {number}", 4, "Connected")
        {
            Binding = ServiceBinding.Remote(_node, Guid.NewGuid(), _new),
            LinkGeneration = 2, ConnectedAtUtc = Start.AddSeconds(1)
        };

    private static Sample Measure(uint id, DateTimeOffset at, WorldMapRegistration[]? maps = null) =>
        new(id, at, 0, 0, 0, 0, null, 4, 0, null) { LinkGeneration = 2, RegisteredMaps = maps };

    private ServiceActionPlan Plan(Service s, string action = "Restart") =>
        new(Guid.NewGuid(), _epoch, Start.AddSeconds(30), s.Id, action, null, new(false, 0), false,
            [new(s.Id, s.Name, 1, 4, false, false, false, true, 1, s.Binding!.RegisteredId!.Value, _old, null, null)], 55)
            { Agent = new("test", _node, 1281) };

    private ServiceVerificationResult Verify(Service s, ServiceVerificationScope scope, Service[] services,
        Sample[] samples, double seconds = 5, string action = "Restart", Guid? identity = null, bool delayed = false)
    {
        var now = Start.AddSeconds(seconds);
        var observation = new AgentObservation(s.Id, _node, "test", delayed ? AgentLink.Delayed : AgentLink.Live,
            action == "Stop" ? AgentProcess.Stopped : AgentProcess.Running, now)
            { RegisteredId = s.Binding!.RegisteredId, ControllableIdentity = _new };
        return ServiceVerificationPolicy.Evaluate(_id, Plan(s, action), scope, Start, Start.AddMinutes(1),
            identity ?? _new, _epoch, services.ToDictionary(x => x.Id), samples.ToDictionary(x => x.ServiceId), observation, now);
    }

    [Theory]
    [InlineData(InstanceServiceKind.Login)]
    [InlineData(InstanceServiceKind.Patch)]
    [InlineData(InstanceServiceKind.TLog)]
    public void ProcessAndNewChannelAreIndependent(InstanceServiceKind kind)
    {
        var s = Item(300, kind);
        var scope = ServiceVerificationPolicy.Capture(s, [s], new Dictionary<uint, Sample>(), Start);
        var measurement = Measure(s.Id, Start.AddSeconds(5));
        Assert.Equal(ServiceReadiness.Ready, Verify(s, scope, [s], [measurement]).Readiness);
        Assert.Equal(ServiceReadiness.Pending, Verify(s, scope, [s], [measurement with { LinkGeneration = 1 }]).Readiness);
        Assert.Equal(ServiceReadiness.Unverified, Verify(s, scope, [s], [measurement], 60).Readiness);
        Assert.Equal(ServiceReadiness.Pending, Verify(s, scope, [s], [measurement], delayed: true).Readiness);
        Assert.Equal(ServiceReadiness.Unverified, Verify(s, scope, [s], [measurement], identity: Guid.NewGuid()).Readiness);
        Assert.Equal(ServiceReadiness.Stopped, Verify(s, scope, [s], [], action: "Stop").Readiness);
        Assert.Equal(ServiceReadiness.ProcessOnly, Verify(s, scope with { HasChannel = false }, [s], []).Readiness);
    }

    [Fact]
    public void MapRequiresANewRegistrationInItsOwnWorldAndDoesNotTrustAnOldPoll()
    {
        var world = Item(100, InstanceServiceKind.World) with { ConnectedAtUtc = Start.AddMinutes(-1) };
        var map = Item(101, InstanceServiceKind.Map);
        Service[] services = [world, map];
        var scope = ServiceVerificationPolicy.Capture(map, services,
            new Dictionary<uint, Sample> { [100] = Measure(100, Start, [new(1, 5, 23)]) }, Start);
        var now = Start.AddSeconds(5);
        var same = Measure(100, now, [new(1, 5, 23)]);
        var current = Measure(100, now, [new(1, 0, 24)]);
        var reply = Measure(101, now);
        Assert.Equal(ServiceReadiness.Pending, Verify(map, scope, services, [reply, same]).Readiness);
        var stale = ServiceVerificationPolicy.Capture(map, services,
            new Dictionary<uint, Sample> { [100] = same with { ReceivedAt = Start.AddSeconds(-10) } }, Start);
        Assert.Equal(ServiceReadiness.Pending, Verify(map, stale, services, [reply, same]).Readiness);
        Assert.Equal(ServiceReadiness.Pending, Verify(map, scope, services,
            [reply, current with { ReceivedAt = map.ConnectedAtUtc!.Value }]).Readiness);
        Assert.Equal(ServiceReadiness.Ready, Verify(map, scope, services, [reply, current]).Readiness);
        Assert.Equal(ServiceReadiness.Unverified, Verify(map, scope,
            [world with { GroupId = 2 }, map], [reply, current]).Readiness);
        Assert.Equal(ServiceReadiness.Unverified, Verify(map, scope, services,
            [Measure(101, Start.AddSeconds(60)), current], 60).Readiness);
    }

    [Fact]
    public void WorldOnlyRequiresExpectedMapsAndDistinguishesMissingFromUnknown()
    {
        var world = Item(100, InstanceServiceKind.World);
        Service[] services = [world, Item(101, InstanceServiceKind.Map), Item(102, InstanceServiceKind.Map, 2),
            Item(103, InstanceServiceKind.Map, 3) with { StatusCode = 1 },
            Item(104, InstanceServiceKind.Map, 4) with { Automation = new(Guid.NewGuid(), true, true) },
            Item(201, InstanceServiceKind.Map) with { GroupId = 2 }];
        var scope = ServiceVerificationPolicy.Capture(world, services, new Dictionary<uint, Sample>(), Start);
        Assert.Equal([101u, 102u], scope.Maps.Select(m => m.Id));
        var at = Start.AddSeconds(60);
        var list = Measure(100, at, [new(1, 7, 45)]);
        var result = Verify(world, scope, services, [list], 60);
        Assert.Equal(ServiceReadiness.Degraded, result.Readiness);
        Assert.Equal(ServiceReadiness.Degraded, Verify(world, scope, services,
            [list with { ReceivedAt = at.AddMilliseconds(450) }], 60.5).Readiness);
        Assert.Equal(ServiceReadiness.Unverified, Verify(world, scope, services,
            [list with { ReceivedAt = at.AddMinutes(2) }], 180).Readiness);
        Assert.Equal(102u, Assert.Single(result.Checks, s => s.State == VerificationState.Missing).ServiceId);
        Assert.Equal(ServiceReadiness.Unverified, Verify(world, scope, services, [Measure(100, at)], 60).Readiness);
        Assert.Equal(ServiceReadiness.Ready, Verify(world, scope, services,
            [Measure(100, at, [new(2, 0, 40), new(1, 3, 39)])], 60).Readiness);
    }

    [Fact]
    public void HistoryDoesNotUsePresentTelemetryOrUpgradeAnUnknownReceipt()
    {
        var s = Item(300, InstanceServiceKind.Login);
        var data = new Snapshot(new(_epoch, 1), new(false, 0), [], [], [], [s],
            new(_epoch, 2, [Measure(s.Id, Start.AddDays(1))], []));
        var frame = MonitoringFrame.Create(data, 1, Start.AddDays(1)) with { Source = MonitoringSource.Live };
        var receipt = new ServiceActionReport(new(_id, "Applied", null, null), Plan(s), Start, Start.AddSeconds(10), Start, []);
        Assert.Null(ServiceReadinessEvaluator.Evaluate(receipt, frame).Verification);
        receipt = receipt with { Verification = new(_id, s.Id, ServiceReadiness.Degraded, [], Start.AddMinutes(1)) };
        Assert.Same(receipt.Verification, ServiceReadinessEvaluator.Evaluate(receipt, frame).Verification);
        var unknown = receipt with { Result = receipt.Result with { State = "Unknown" }, InstanceReserved = true };
        var result = ServiceReadinessEvaluator.Evaluate(unknown, frame, true);
        Assert.True(result.RequiresReview);
        Assert.Null(result.Verification);
    }
}
