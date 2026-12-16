using FourOpen.Orchestrator.Contracts.V2;
using Microsoft.Extensions.Options;
using FourOpen.Orchestrator.Protocol;
using MessagePack;
using MessagePack.Resolvers;
using System.Text.Json;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed class ServicePolicyTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1800000000);
    private static Service Node(uint id, bool up = true, byte group = 1, byte type = Proto.SVRGRP_MAPSVR) =>
        new(id, group, type, 1, 1, $"Service #{id}", up ? Proto.SvcRunning : Proto.SvcStopped,
            up ? "Connected" : "Disconnected")
        { LinkGeneration = 2, ControlMode = "Managed", RestartEnabled = true, RestartPersisted = true };

    private static Snapshot Frame(params Service[] services)
    {
        var epoch = Guid.NewGuid();
        return new(new(epoch, 8), new(true, 1), [], [], [], services, new(epoch, 42,
            services.Select(x => new ServiceSample(x.Id, Now, 1, 2, 1, 5, Now, 5, 0, null)
                { LinkGeneration = 2 }).ToArray(), []) { CapturedAtUtc = Now, LastMonitorCycleUtc = Now });
    }

    private static ServicePolicyEvaluator Policy(params DependencyRule[] rules) =>
        new(Options.Create(new PolicyOptions { Rules = rules.ToList() }));

    [Fact]
    public void CyclesBlockTheirDependentsButLeaveOtherGroupsAlone()
    {
        var policy = Policy(new(1, 2, DependencyKind.Requires), new(1, 2, DependencyKind.Before),
            new(3, 1, DependencyKind.RequiresHealthy), new(9, 8, DependencyKind.Wants));
        var frame = Frame(Node(1), Node(2), Node(3, false), Node(4, false, 2));
        var report = policy.Evaluate(frame, new Dictionary<uint, ProcessObservation>());
        Assert.Equal(8, report.TopologySequence);
        Assert.Equal(new uint[] { 9 }, report.MissingSources);
        Assert.Equal(PolicyReason.Cycle, report.Services[0].Reason);
        Assert.Equal(PolicyReason.Cycle, report.Services[1].Reason);
        Assert.Equal(Recommendation.Blocked, report.Services[2].Recommendation);
        Assert.Equal(Recommendation.WouldStart, report.Services[3].Recommendation);
        Assert.Equal(Proto.SvcStopped, frame.Services[3].StatusCode);
    }

    [Fact]
    public void DistinguishesMonitoringFromRegistrationAndStaleOrReplacedLinks()
    {
        var policy = Policy(new(1, 2, DependencyKind.RequiresHealthy), new(3, 2, DependencyKind.RequiresRegistration));
        var f = Frame(Node(1, false), Node(2), Node(3));
        var processes = new Dictionary<uint, ProcessObservation>();
        ServiceAdvice Read(Snapshot x) => policy.Evaluate(x, processes).Services[0];
        Assert.Equal(Recommendation.WouldStart, Read(f).Recommendation);
        Assert.Equal(PolicyReason.DependencyUnknown, policy.Evaluate(f, processes).Services[2].Reason);
        var unknown = f with { Services = [Node(1, false), Node(2) with { LinkGeneration = 7 }] };
        Assert.Equal(Recommendation.Wait, Read(unknown).Recommendation);
        Assert.Equal(PolicyReason.Stale, Read(f with { Latest = f.Latest with { LastMonitorCycleUtc = Now.AddSeconds(-5) } }).Reason);
        var missing = Read(Frame(Node(1, false)));
        Assert.Equal(CheckState.Missing, Assert.Single(missing.Checks).State);
        Assert.Equal(Recommendation.Blocked, missing.Recommendation);
        Assert.Equal(Recommendation.Degraded, Read(Frame(Node(1), Node(2, false))).Recommendation);
        processes[1] = new(false, true);
        Assert.Equal(PolicyReason.Cooldown, Read(f).Reason);
        processes[1] = new(true, false);
        Assert.Equal(PolicyReason.InProgress, Read(f).Reason);
    }

    [Theory]
    [InlineData("present", CheckState.Satisfied)]
    [InlineData("zero", CheckState.Satisfied)]
    [InlineData("empty", CheckState.Unmet)]
    [InlineData("other-map", CheckState.Unmet)]
    [InlineData("legacy", CheckState.Unknown)]
    [InlineData("wrong-group", CheckState.Unknown)]
    [InlineData("wrong-type", CheckState.Unknown)]
    [InlineData("old-link", CheckState.Unknown)]
    [InlineData("old-sample", CheckState.Unknown)]
    [InlineData("late-poll", CheckState.Unknown)]
    [InlineData("map-reconnected", CheckState.Unknown)]
    [InlineData("world-reconnected", CheckState.Unknown)]
    [InlineData("offline", CheckState.Unknown)]
    public void RegistrationNeedsACompleteCurrentReportFromTheCorrectWorld(string variant, CheckState expected)
    {
        var map = Node(1) with { ConnectedAtUtc = variant == "map-reconnected" ? Now : Now.AddMinutes(-1) };
        var world = Node(2, variant != "offline", group: variant == "wrong-group" ? (byte)2 : (byte)1,
            type: variant == "wrong-type" ? Proto.SVRGRP_MAPSVR : Proto.SVRGRP_WORLDSVR) with
            { ConnectedAtUtc = variant == "world-reconnected" ? Now : Now.AddMinutes(-1) };
        var frame = Frame(map, world);
        frame.Latest.Services[1] = frame.Latest.Services[1] with
        {
            LinkGeneration = variant == "old-link" ? 1 : 2,
            ReceivedAt = variant == "old-sample" ? Now.AddSeconds(-6) : Now,
            PingMs = variant == "late-poll" ? 5500u : 5u,
            RegisteredMaps = variant switch
            {
                "empty" => [],
                "legacy" => null,
                "other-map" => [new(2, 2, 17)],
                "zero" => [new(1, 0, 17)],
                _ => [new(1, 2, 17)]
            }
        };
        var report = Policy(new DependencyRule(1, 2, DependencyKind.RequiresRegistration))
            .Evaluate(frame, new Dictionary<uint, ProcessObservation>());
        Assert.Equal(expected, report.Services[0].Checks.Single(c => c.Kind == DependencyKind.RequiresRegistration).State);
    }

    [Fact]
    public void WorldRestartUsesRealTypeAndGroupAndNeverClaimsWorldRegistration()
    {
        var f = Frame(Node(1, false), Node(2, true, 1, Proto.SVRGRP_WORLDSVR) with { RestartEnabled = false },
            Node(3, false, 2), Node(4, false) with { ControlMode = "MonitorOnly" });
        var rows = Policy().Evaluate(f, new Dictionary<uint, ProcessObservation>()).Services;
        Assert.Equal(PolicyReason.WorldRestartDisabled, rows[0].Reason);
        Assert.Equal(DependencyKind.WorldRestart, Assert.Single(rows[0].Checks).Kind);
        Assert.Equal(Recommendation.WouldStart, rows[2].Recommendation);
        Assert.NotEqual(Recommendation.WouldStart, rows[3].Recommendation);
    }

    [Fact]
    public void OptionalEdgesAreNotStartupCyclesAndConflictsAreSymmetric()
    {
        var policy = Policy(new(1, 2, DependencyKind.Wants), new(2, 1, DependencyKind.Wants),
            new(1, 3, DependencyKind.ConflictsWith), new(4, 1, DependencyKind.StopWith));
        var rows = policy.Evaluate(Frame(Node(1), Node(2, false), Node(3, false), Node(4)),
            new Dictionary<uint, ProcessObservation>()).Services;
        Assert.Equal(Recommendation.Degraded, rows[0].Recommendation);
        Assert.Equal(Recommendation.WouldStart, rows[1].Recommendation);
        Assert.Equal(Recommendation.Blocked, rows[2].Recommendation);
        Assert.Equal(CheckState.Informational, Assert.Single(rows[3].Checks).State);
    }

    [Fact]
    public void MissingIntentMaintenanceAndUnpersistedSettingsNeverSuggestAStart()
    {
        var policy = new ServicePolicyEvaluator(Options.Create(new PolicyOptions { Maintenance = [1] }));
        var f = Frame(Node(1, false), Node(2, false) with { RestartEnabled = false },
            Node(3, false) with { RestartPersisted = false }, Node(4, false));
        var rows = policy.Evaluate(f with { AutoStart = new(false, 2) }, new Dictionary<uint, ProcessObservation>()).Services;
        Assert.Equal(Recommendation.Maintenance, rows[0].Recommendation);
        Assert.Equal(Recommendation.RepairSetting, rows[2].Recommendation);
        Assert.Equal(PolicyReason.AutoStartOff, rows[3].Reason);
        Assert.Equal(PolicyReason.RestartOff, policy.Evaluate(f, new Dictionary<uint, ProcessObservation>()).Services[1].Reason);
        Assert.DoesNotContain(rows, item => item.Recommendation == Recommendation.WouldStart);
    }

    [Fact]
    public void LongChainsPropagateFailuresRegardlessOfSnapshotOrder()
    {
        var policy = Policy(Enumerable.Range(1, 1024).Select(id =>
            new DependencyRule((uint)id, (uint)id + 1, DependencyKind.RequiresHealthy)).ToArray());
        var frame = Frame(Enumerable.Range(1, 1025).Select(id => Node((uint)id, id is not (1 or 1025))).ToArray());
        var report = policy.Evaluate(frame, new Dictionary<uint, ProcessObservation>());
        Assert.Equal(Recommendation.Blocked, report.Services[0].Recommendation);
        Assert.Equal(Recommendation.Degraded, report.Services[500].Recommendation);
    }

    [Fact]
    public void MissingFirstHeartbeatTimesOutAndAnUnverifiedLinkNeverSuggestsStarting()
    {
        var f = Frame(Node(1, false) with { LinkState = "Unknown" },
            Node(2) with { ConnectedAtUtc = Now.AddSeconds(-61) });
        var rows = Policy().Evaluate(f with { Latest = f.Latest with { Services = [] } },
            new Dictionary<uint, ProcessObservation>()).Services;
        Assert.Equal(Recommendation.Unknown, rows[0].Recommendation);
        Assert.Equal(PolicyReason.Timeout, rows[1].Reason);
    }

    [Fact]
    public void OneWayLinkBetweenCyclesIsNotItselfACycle()
    {
        var policy = Policy(new(1, 2, DependencyKind.Requires), new(2, 1, DependencyKind.Requires),
            new(3, 4, DependencyKind.Requires), new(4, 3, DependencyKind.Requires),
            new(1, 3, DependencyKind.Requires));
        var row = policy.Evaluate(Frame(Node(1), Node(2), Node(3), Node(4)),
            new Dictionary<uint, ProcessObservation>()).Services[0];
        Assert.Equal(CheckState.Cycle, row.Checks.Single(x => x.TargetId == 2).State);
        Assert.NotEqual(CheckState.Cycle, row.Checks.Single(x => x.TargetId == 3).State);
    }

    [Fact]
    public void PendingStopOnAnotherGroupNeverCountsAsHealthy()
    {
        var policy = Policy(new DependencyRule(1, 2, DependencyKind.RequiresHealthy));
        var f = Frame(Node(1, false), Node(2, true, 2));
        var report = policy.Evaluate(f, new Dictionary<uint, ProcessObservation> { [2] = new(true, false) });
        Assert.Equal(Recommendation.Wait, report.Services[0].Recommendation);
        Assert.Equal(CheckState.Unknown, Assert.Single(report.Services[0].Checks).State);
    }

    [Fact]
    public void InvalidConfigurationFailsAtStartup()
    {
        Assert.Throws<InvalidOperationException>(() => Policy(new DependencyRule(1, 0, DependencyKind.Requires)));
        Assert.Throws<InvalidOperationException>(() => Policy(new DependencyRule(1, 2, DependencyKind.WorldRestart)));
        Assert.Throws<InvalidOperationException>(() => Policy(new DependencyRule(1, 2, (DependencyKind)500)));
    }

    public sealed record PreviousTelemetry(Guid ServerEpoch, long SampleSequence, ServiceSample[] Services,
        MachineSample[] Machines);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OptionalObservationWorksWithOlderReadersAndWriters(bool binary)
    {
        var options = MessagePackSerializerOptions.Standard.WithResolver(ContractlessStandardResolver.Instance);
        TOut Convert<TIn, TOut>(TIn value) => binary
            ? MessagePackSerializer.Deserialize<TOut>(MessagePackSerializer.Serialize(value, options), options)
            : JsonSerializer.Deserialize<TOut>(JsonSerializer.Serialize(value))!;
        var f = Frame(Node(1));
        var current = f.Latest with { Observation = Policy().Evaluate(f, new Dictionary<uint, ProcessObservation>()) };
        var older = Convert<Telemetry, PreviousTelemetry>(current);
        Assert.Equal(42, older.SampleSequence);
        Assert.Null(Convert<PreviousTelemetry, Telemetry>(older).Observation);
        Assert.Equal(1u, Assert.Single(Convert<Telemetry, Telemetry>(current).Observation!.Services).ServiceId);
    }
}
