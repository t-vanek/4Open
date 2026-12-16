using FourOpen.Orchestrator.Contracts.V2;
using Sample = FourOpen.Orchestrator.Contracts.V2.ServiceSample;

namespace FourOpen.Admin.Client.Tests;

public sealed class ServiceMonitoringTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeSeconds(1800000000);
    private static readonly Guid Epoch = Guid.NewGuid();
    private sealed class Clock : TimeProvider
    {
        public override long TimestampFrequency => 1000;
        public long Milliseconds;
        public override long GetTimestamp() => Milliseconds;
        // Deliberately skewed workstation clock.
        public override DateTimeOffset GetUtcNow() => Start.AddDays(10);
    }

    private static Snapshot State(long sample = 42, long revision = 2, long connection = 7, int seconds = 0)
    {
        var time = Start.AddSeconds(seconds);
        var service = new Service(66562, 1, 4, 2, 1, "Map 02", 4, "Connected")
            { LinkGeneration = connection, ControlMode = "Managed", ConnectedAtUtc = Start };
        var measurement = new Sample(service.Id, Start, 1, 0, 0, 128, null, 0, 0, null) { LinkGeneration = 7 };
        return new(new(Epoch, revision), new(true, 1), [], [], [], [service],
            new(Epoch, sample, [measurement], []) { CapturedAtUtc = time, LastMonitorCycleUtc = time });
    }

    [Fact]
    public void DomainPopulationCountsVisibleWorldsExactlyOnceAndRejectsPartialTotals()
    {
        var state = State();
        var map = state.Services[0];
        var first = map with { TypeId = 3, Id = 101 };
        var second = first with { Id = 201, GroupId = 2 };
        var sample = state.Latest.Services[0];
        var frame = MonitoringFrame.Create(state with
        {
            Services = [first, second, map],
            Latest = state.Latest with { Services = [sample, sample with { ServiceId = 101, Users = 0 },
                sample with { ServiceId = 201, Users = 33 }] }
        }, 1, Start) with { Source = MonitoringSource.Live };
        var totals = InstancePopulation.Read(frame, [0, 1, 1, 2]);
        Assert.Equal(2, totals.ByGroup.Count);
        Assert.Equal(33u, totals.Total);
        Assert.Equal(0u, InstancePopulation.Read(frame, [1]).Total);
        Assert.Null(InstancePopulation.Read(frame, []).Total);
        Assert.Null(InstancePopulation.Read(frame, [1, 2, 3]).Total);
        Assert.Null(InstancePopulation.Read(frame with { Source = MonitoringSource.Offline }, [1, 2]).Total);
        Assert.Null(InstancePopulation.Read(frame with { ServerNow = Start.AddSeconds(6) }, [1, 2]).Total);
        Assert.Null(InstancePopulation.Read(frame with { Services = frame.Services.Add(202, second with { Id = 202 }) }, [1, 2]).Total);
        var partial = InstancePopulation.Read(frame with { Samples = frame.Samples.Remove(201) }, [1, 2]);
        Assert.Null(partial.Total);
        Assert.Null(partial.ByGroup[2]);
        Assert.Equal(0u, partial.ByGroup[1]);
    }

    [Fact]
    public void DomainMetricsExpireOnServerClockAndRequireALiveAgent()
    {
        var agent = new AgentObservation(0, Guid.NewGuid(), "Praha", AgentLink.Live, AgentProcess.Running, Start);
        var sample = new InfrastructureSample(Start, Start.AddSeconds(5), "Linux", "6", "x64", true, 4,
            500, 0, null, null, null, null, null, null);
        var result = new InfrastructureOverview("lab", agent, Start, sample);
        Assert.Same(sample, result.Current(Start.AddMilliseconds(4999)));
        Assert.Null(result.Current(Start.AddSeconds(5)));
        Assert.Null(result.Current(Start.AddSeconds(-2)));
        Assert.Null((result with { Sample = null }).Current(Start));
        Assert.Null((result with { Agent = agent with { Link = AgentLink.Delayed } }).Current(Start));
        Assert.Null((result with { Sample = sample with { ExpiresAtUtc = Start.AddSeconds(60) } }).Current(Start));
        Assert.Null((result with { Sample = sample with { MeasuredAtUtc = Start.AddSeconds(1) } }).Current(Start));
    }

    [Fact]
    public void AgentServicesUseTheirOwnIdentityAgeAndProcessAcrossTelemetryUpdates()
    {
        var state = State();
        var id = Guid.NewGuid();
        var service = state.Services[0] with { Binding = ServiceBinding.Observer(id), ControlMode = "MonitorOnly" };
        var patch = new AgentObservation(1281, id, "Praha", AgentLink.Live, AgentProcess.Running, Start);
        var map = patch with { ServiceId = service.Id, SampleAgeMs = 800, Process = AgentProcess.Stopped };
        MonitoringFrame Read(AgentObservation reading, int ms = 0) => MonitoringFrame.Create(state with
        {
            Latest = state.Latest with { Agent = patch, AgentServices = [patch, reading] }
        }, 1, Start.AddMilliseconds(ms)) with { Source = MonitoringSource.Live };
        Assert.Equal(ServiceStatus.Stopped, ServiceHealthEvaluator.Evaluate(Read(map), service).Process);
        Assert.Equal(AgentLink.Delayed, Read(map, 4200).AgentFor(service)!.Link);
        Assert.Equal(ServiceStatus.Unmanaged, ServiceHealthEvaluator.Evaluate(Read(map, 4200), service).Process);
        Assert.Null(Read(map with { NodeId = Guid.NewGuid() }).AgentFor(service));
        Assert.Equal(AgentProcess.Unknown, (Read(map) with { Source = MonitoringSource.Offline }).AgentFor(service)!.Process);
    }

    [Fact]
    public void PlannedStopSuppressesOnlyTheExpectedAlertAndKeepsAgentFailuresVisible()
    {
        var state = State();
        var id = Guid.NewGuid();
        var service = state.Services[0] with { Binding = ServiceBinding.Observer(id), LinkState = "NotConfigured",
            Automation = new(Guid.NewGuid(), true, true) };
        var map = new AgentObservation(service.Id, id, "Praha", AgentLink.Live, AgentProcess.Stopped, Start);
        ServiceProblem[] Problems(Service target, AgentObservation reading)
        {
            var frame = MonitoringFrame.Create(state with
            {
                Services = [target], Latest = state.Latest with { AgentServices = [reading] }
            }, 1, Start) with { Source = MonitoringSource.Live };
            return ServiceIssueEvaluator.Evaluate(frame, target, ServiceHealthEvaluator.Evaluate(frame, target)).ToArray();
        }
        Assert.Empty(Problems(service, map));
        Assert.Equal(ServiceIssueCode.AgentStopped, Assert.Single(Problems(service with { Automation = null }, map)).Code);
        Assert.Equal(ServiceIssueCode.AgentStopped, Assert.Single(Problems(service with
            { Automation = new(Guid.NewGuid(), true, false) { Hold = "World" } }, map)).Code);
        Assert.Contains(Problems(service, map with { Link = AgentLink.Offline }), p => p.Code == ServiceIssueCode.AgentUnavailable);
        Assert.Contains(Problems(service with { LinkState = "Connected" }, map), p => p.Code == ServiceIssueCode.ConnectedWhileStopped);
    }

    [Fact]
    public void AdviceRequiresTheExactTopologyAndServerEpoch()
    {
        var state = State();
        var observation = new PolicyObservation(2, [new(66562, Recommendation.Observe, PolicyReason.None, [])], [900u]);
        MonitoringFrame Read(Telemetry t) => MonitoringFrame.Create(state with { Latest = t }, 1, Start);
        Assert.False(Read(state.Latest).HasObservation);
        var telemetry = state.Latest with { Observation = observation };
        var current = Read(telemetry);
        Assert.True(current.HasObservation);
        Assert.Equal(Recommendation.Observe, current.Advice[66562].Recommendation);
        Assert.Equal(900u, Assert.Single(current.MissingPolicySources));
        foreach (var other in new[] { telemetry with { ServerEpoch = Guid.NewGuid() },
            telemetry with { Observation = observation with { TopologySequence = 1 } } })
        {
            var frame = Read(other);
            Assert.False(frame.HasObservation);
            Assert.Empty(frame.Advice);
            Assert.Empty(frame.MissingPolicySources);
        }
    }

    [Fact]
    public void HistorySkipsDuplicatesAndBreaksLinesOnReconnectAndLostMonitoring()
    {
        var history = new ServiceMetricsHistory();
        void Add(int second, long link = 7, bool live = true)
        {
            var state = State(connection: link, seconds: second);
            var sample = state.Latest.Services.Single() with { ReceivedAt = Start.AddSeconds(second), LinkGeneration = link };
            var frame = MonitoringFrame.Create(state with { Latest = state.Latest with { Services = [sample] } }, 1, Start)
                with { Source = live ? MonitoringSource.Live : MonitoringSource.Offline, ServerNow = sample.ReceivedAt };
            var service = state.Services.Single();
            history.Observe(frame, service, ServiceHealthEvaluator.Evaluate(frame, service));
        }

        Add(0); Add(0); Add(3); Add(5); Add(10, 8); Add(11, 8, false); Add(15, 8); Add(20, 8);
        Assert.Equal(5, history.Count);
        Assert.Equal(new[] { false, true, true, false }, history.Since(Start.AddSeconds(5)).Select(x => x.Gap));
    }

    [Theory]
    [InlineData(0, ServiceResponse.Healthy)]
    [InlineData(60000, ServiceResponse.Healthy)]
    [InlineData(60001, ServiceResponse.Timeout)]
    public void ResponseThresholdIsIndependentOfTransport(int milliseconds, ServiceResponse expected)
    {
        var frame = MonitoringFrame.Create(State(), 1, Start) with
            { Source = MonitoringSource.Live, ServerNow = Start.AddMilliseconds(milliseconds) };
        var service = frame.Services[66562];
        Assert.Equal(expected, ServiceHealthEvaluator.Evaluate(frame, service).Response);
        var next = service with { LinkGeneration = 8 };
        Assert.Equal(milliseconds > 60000 ? ServiceResponse.Timeout : ServiceResponse.Waiting,
            ServiceHealthEvaluator.Evaluate(frame, next).Response);
        Assert.Equal(ServiceResponse.NoData, ServiceHealthEvaluator.Evaluate(frame, next with { ConnectedAtUtc = null }).Response);
        Assert.Equal(ServiceResponse.Unverified, ServiceHealthEvaluator.Evaluate(frame, next with { LinkGeneration = null }).Response);
        Assert.Equal(ServiceStatus.Unmanaged, ServiceHealthEvaluator.Evaluate(frame, service with { ControlMode = "MonitorOnly" }).Process);
        Assert.Equal(ServiceResponse.Disconnected, ServiceHealthEvaluator.Evaluate(frame, service with { LinkState = "Disconnected" }).Response);
    }

    [Fact]
    public void CursorAndSampleAreMergedIndependently()
    {
        var merged = MonitoringCoordinator.Merge(State(), State(41, 3, 8));
        Assert.Equal(42, merged.Latest.SampleSequence);
        Assert.Equal(3, merged.Cursor.Sequence);
        Assert.Equal(8, merged.Services[0].LinkGeneration);
        Assert.Equal(7, merged.Latest.Services[0].LinkGeneration);
        Assert.Equal(42, MonitoringCoordinator.Merge(State(), State(41)).Latest.SampleSequence);
        var newer = MonitoringCoordinator.Merge(merged, State(48, 2));
        Assert.Equal(48, newer.Latest.SampleSequence);
        Assert.Equal(3, newer.Cursor.Sequence);
        Assert.Throws<InvalidDataException>(() => MonitoringCoordinator.Merge(newer,
            State() with { Cursor = new(Guid.NewGuid(), 0) }));
    }

    [Fact]
    public void StaleCopiesDoNotRestoreLiveStatusAndEpochRequiresANewProbe()
    {
        var clock = new Clock();
        var monitor = new MonitoringCoordinator(clock);
        monitor.Publish(State(41), 1);
        monitor.Calibrate(new(Epoch, Start, Start), 0);
        Assert.Equal(MonitoringSource.Synchronizing, monitor.Read(true).Source);
        monitor.Publish(State(), 1);
        clock.Milliseconds = 4999;
        Assert.Equal(MonitoringSource.Live, monitor.Read(true).Source);
        clock.Milliseconds = 5000;
        monitor.Publish(State(), 1);
        Assert.Equal(MonitoringSource.Delayed, monitor.Read(true).Source);
        Assert.True(monitor.NeedsRefresh);
        Assert.Equal(MonitoringSource.Offline, monitor.Read(false).Source);
        monitor.Synchronized();
        Assert.Equal(MonitoringSource.Delayed, monitor.Read(true).Source);
        monitor.Publish(State(43, seconds: 5), 1);
        monitor.Synchronized();
        Assert.Equal(MonitoringSource.Live, monitor.Read(true).Source);
        var epoch = Guid.NewGuid();
        var reset = State(1, 0) with { Cursor = new(epoch, 0), Latest = State(1).Latest with { ServerEpoch = epoch } };
        monitor.Publish(reset, 2);
        monitor.Calibrate(new(Epoch, Start, Start), 5000);
        Assert.True(monitor.NeedsProbe);
        Assert.Equal(MonitoringSource.Synchronizing, monitor.Read(true).Source);
    }

    [Fact]
    public void AdvancingProjectionCannotConcealFrozenMonitorCycle()
    {
        var clock = new Clock();
        var monitor = new MonitoringCoordinator(clock);
        monitor.Publish(State(), 1);
        monitor.Calibrate(new(Epoch, Start, Start), 0);
        clock.Milliseconds = 6000;
        var state = State(43, seconds: 6);
        monitor.Publish(state with { Latest = state.Latest with { LastMonitorCycleUtc = Start } }, 1);
        Assert.Equal(MonitoringSource.Delayed, monitor.Read(true).Source);
        Assert.True(monitor.NeedsRefresh);
    }
}
