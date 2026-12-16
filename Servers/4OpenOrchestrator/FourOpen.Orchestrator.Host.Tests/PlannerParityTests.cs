using System.Net.Http.Json;
using FourOpen.Orchestrator.Contracts.V2;
using FourOpen.Orchestrator.Core.Control;
using FourOpen.Orchestrator.Core.Ops;
using FourOpen.Orchestrator.Planning;
using FourOpen.Orchestrator.Protocol;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed class PlannerParityTests
{
    private sealed class Local : IServiceController, IPlatformMonitor
    {
        public Guid? Identity = Guid.NewGuid();
        public TaskCompletionSource<bool>? PendingStop;
        public readonly List<uint> Observed = [];
        public uint? GetStatus(ServiceInstance s) => s.Process == null ? null : s.Status;
        // The same owned handle survives while a graceful stop is pending.
        public Guid? GetProcessIdentity(ServiceInstance s) => GetStatus(s) is Proto.SvcRunning or Proto.SvcStopPending ? Identity : null;
        public ProcessReading ObserveProcess(ServiceInstance s)
        {
            Observed.Add(s.Id);
            return new(GetStatus(s), GetProcessIdentity(s));
        }
        public PlatformSample? Sample(byte machineId) => null;
        public bool Start(ServiceInstance s) => throw new InvalidOperationException("Preview started a process.");
        public Task<bool> StopAsync(ServiceInstance s, CancellationToken token) =>
            PendingStop?.Task ?? throw new InvalidOperationException("Preview stopped a process.");
    }

    private sealed class Containers : HttpMessageHandler
    {
        public bool Running;
        public Guid Identity = Guid.NewGuid();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            return Task.FromResult(new HttpResponseMessage { Content = JsonContent.Create(new { Running, Identity }) });
        }
    }

    private readonly Local _local = new();
    private readonly ControlService _worker;
    private readonly Guid _epoch = Guid.NewGuid();
    private static readonly AutoStartSetting Setting = new(true, 7);
    private static readonly AccessPolicy Policy = new(new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?> { ["ServiceGroups:Roles:3"] = "1" }).Build());

    public PlannerParityTests() =>
        _worker = new(new(), null, NullLogger<ControlService>.Instance, _local, _local, null!);

    private ServiceInstance Add(byte type, string mode, byte instance = 1)
    {
        byte group = (byte)(type is 3 or 4 ? 1 : 0);
        var (host, name) = type switch
        {
            2 => ("loginsvr", "TLOGIN_GSP"), 3 => ("worldsvr", "TWORLD_GSP"),
            4 => ("mapsvr", "TMAP_GSP"), 5 => ("patchsvr", "TPATCH_GSP"),
            7 => ("logsvr", "TLOG_GSP"), _ => throw new ArgumentOutOfRangeException(nameof(type))
        };
        var service = new ServiceInstance
        {
            Id = Proto.MakeSvrId(group, type, instance), Name = name, ServerId = instance,
            Group = new() { GroupId = group }, SvrType = new() { Type = type },
            Machine = new() { Name = mode == "docker" ? host : "node" },
            Process = mode == "local" ? new() { StopTimeoutSeconds = 120 } : null,
            ObservationOnly = mode == "agent", ManagerControl = mode == "local",
            Status = Proto.SvcRunning, LinkGeneration = 3, SampleGeneration = 3,
            ReceivedAt = _worker.LastMonitorCycle, Users = 13, Sessions = 4
        };
        _worker.State.Services.Add(service.Id, service);
        return service;
    }

    private ServiceActionPlan? Compare(ServiceActionQuery query, ServicePlanReader reader, DockerControl? docker,
        DateTimeOffset now)
    {
        var old = ReferencePlanner032.Capture(_worker, _local, _epoch, Setting, query, now, out var error, docker);
        var capture = reader.Read(_worker, _epoch, Setting, query, now);
        var actual = capture.Decide(old?.PlanId ?? Guid.Empty);
        if (old == null)
        {
            Assert.Null(actual.Plan);
            Assert.Equal(error, actual.Error);
            return null;
        }
        var plan = Assert.IsType<ServiceActionPlan>(actual.Plan);
        Assert.Equal(old.Targets, plan.Targets);
        Assert.Equal(old, plan with { Targets = old.Targets });
        Assert.True(PlanGuard.Matches(old, plan));
        foreach (var role in new[] { 1, 3, 7 })
        {
            var op = new Operator(Guid.NewGuid(), role, Guid.NewGuid());
            bool allowed = Policy.Can(op, AccessPolicy.Operations) && Policy.CanService(op, old.Action)
                && Policy.AllowsServiceGroup(op, old.ServiceId == 0 ? null : old.Targets[0].GroupId);
            Assert.Equal(allowed, Commands.Authorized(Policy, op, plan));
        }
        return plan;
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(7)]
    public async Task OriginalDecisionsAndImpactForEveryDriver(byte type)
    {
        await _worker.OnTickAsync();
        var now = _worker.LastMonitorCycle;
        foreach (var mode in type == 5 ? new[] { "local", "docker", "monitor", "agent" } : ["local", "docker", "monitor"])
        {
            _worker.State.Services.Clear();
            var primary = Add(type, mode);
            var map = Add(4, "local", 2);
            var world = Add(3, "local", 2);
            var handler = new Containers();
            using var docker = new DockerControl(TimeProvider.System, new HttpClient(handler) { BaseAddress = new("http://localhost/") });
            var reader = new ServicePlanReader(_local, docker);
            foreach (var running in new[] { false, true })
            foreach (var connected in new[] { false, true })
            foreach (var verified in new[] { false, true })
            foreach (var sample in new[] { "current", "expired", "previous-link", "future" })
            {
                primary.Status = running ? Proto.SvcRunning : Proto.SvcStopped;
                primary.Conn = connected ? new(null!) : null;
                primary.ReceivedAt = sample switch
                {
                    "expired" => now.AddSeconds(-6), "future" => now.AddSeconds(1), _ => now
                };
                primary.SampleGeneration = sample == "previous-link" ? 2 : 3;
                world.ManagerControl = sample != "expired";
                map.Conn = new(null!);
                handler.Running = running;
                handler.Identity = verified ? Guid.NewGuid() : Guid.Empty;
                _local.Identity = verified ? Guid.NewGuid() : null;
                if (mode == "docker") await docker.Poll(primary.Machine.Name, default);
                foreach (var (action, enabled) in new (string, bool?)[] {
                    ("Start", null), ("Stop", null), ("Restart", null), ("Reconnect", null),
                    ("RestartPolicy", true), ("RestartPolicy", false), ("AutoStart", false) })
                {
                    var q = new ServiceActionQuery(Guid.NewGuid(), action == "AutoStart" ? 0u : primary.Id, action, enabled);
                    var plan = Compare(q, reader, docker, now);
                    if (mode == "agent" && action != "AutoStart") Assert.Null(plan);
                    if (plan != null && action == "Stop")
                        Assert.Equal(type == 3 && mode == "local" ? 3 : 1, plan.Targets.Length);
                }
            }
        }
    }

    [Fact]
    public async Task BusyGroupAndMissingTargetAreRejectedBeforeProcessObservation()
    {
        await _worker.OnTickAsync();
        var now = _worker.LastMonitorCycle;
        var world = Add(3, "local");
        var map = Add(4, "local");
        var reader = new ServicePlanReader(_local, null);
        _local.PendingStop = new();
        var effect = _worker.ExecuteProcess(world, false, _local.Identity);
        Assert.False(effect.IsCompleted);
        foreach (var target in new[] { world, map })
        {
            var query = new ServiceActionQuery(Guid.NewGuid(), target.Id, "Stop");
            Assert.Null(Compare(query, reader, null, now));
            Assert.Equal("Busy", reader.Read(_worker, _epoch, Setting, query, now).Error);
        }
        Assert.Null(Compare(new(Guid.NewGuid(), 999, "Stop"), reader, null, now));
        Assert.Empty(_local.Observed);
        _local.PendingStop.SetResult(false);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!effect.IsCompleted)
        {
            await Task.Delay(10, limit.Token);
            await _worker.OnTickAsync();
        }
        Assert.False((await effect).Success);
    }

    [Fact]
    public async Task ExecutionCannotTurnAnUnknownActionIntoALocalStopOrUseAReplacedTarget()
    {
        await _worker.OnTickAsync();
        var map = Add(4, "local");
        var plan = Compare(new(Guid.NewGuid(), map.Id, "Stop"), new(_local, null), null, _worker.LastMonitorCycle)!;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ServiceExecution.Begin(_worker, plan with { Action = "Unsupported" }));
        map.LinkGeneration++;
        await Assert.ThrowsAsync<InvalidOperationException>(() => ServiceExecution.Begin(_worker, plan));
        Assert.Equal(Proto.SvcRunning, map.Status);
    }

    [Fact]
    public async Task SnapshotRemainsDetachedAfterControlStateChanges()
    {
        await _worker.OnTickAsync();
        var now = _worker.LastMonitorCycle;
        var map = Add(4, "local");
        Add(3, "local");
        map.Conn = new(null!);
        var reader = new ServicePlanReader(_local, null);
        var q = new ServiceActionQuery(Guid.NewGuid(), map.Id, "Stop");
        var snapshot = reader.Read(_worker, _epoch, Setting, q, now);
        Assert.Equal(new[] { map.Id }, _local.Observed);
        var id = Guid.NewGuid();
        var first = snapshot.Decide(id).Plan!;
        Assert.Equal(13u, Assert.Single(first.Targets).Users);
        var lifecycle = first.Targets[0].Lifecycle;
        first.Targets[0] = first.Targets[0] with { Name = "modified" };
        map.Status = Proto.SvcStopped;
        map.Users = 100;
        map.LinkGeneration++;
        _worker.State.Services.Clear();
        var repeated = snapshot.Decide(id).Plan!;
        var target = Assert.Single(repeated.Targets);
        Assert.Equal("TMAP_GSP", target.Name);
        Assert.Equal(lifecycle, target.Lifecycle);
        Assert.Equal(13u, target.Users);
        Assert.Equal(3, target.LinkGeneration);
        Assert.Equal(Proto.SvcRunning, target.StatusCode);
        Assert.Equal("ServiceUnavailable", reader.Read(_worker, _epoch, Setting, q, now).Error);
        Assert.Equal("MonitoringStale", reader.Read(_worker, _epoch, null, q, now).Error);
        Assert.Single(_local.Observed);
    }

    [Fact]
    public async Task RevalidationProtectsIdentityOfEveryMemberAndNeverUsesMutableCountsAsIdentity()
    {
        await _worker.OnTickAsync();
        var world = Add(3, "local");
        var map = Add(4, "local");
        map.Conn = new(null!);
        var plan = Compare(new(Guid.NewGuid(), world.Id, "Stop"), new(_local, null), null, _worker.LastMonitorCycle)!;
        var member = plan.Targets.Single(t => t.ServiceId == map.Id);
        foreach (var changed in new[] {
            member with { Lifecycle = Guid.NewGuid() }, member with { LinkGeneration = 4 },
            member with { ProcessIdentity = Guid.NewGuid() }, member with { GroupId = 2 },
            member with { RestartPersisted = false }, member with { Activity = ServiceActivity.Connections },
            member with { Users = 999 }, member with { Users = null }, member with { Container = "mapsvr" } })
        {
            var next = plan with { Targets = plan.Targets.Select(t => t == member ? changed : t).ToArray() };
            Assert.Equal(ReferencePlanner032.Matches(plan, next), PlanGuard.Matches(plan, next));
            if (changed.GroupId != 1)
                Assert.False(Commands.Authorized(Policy, new(Guid.NewGuid(), 3, Guid.NewGuid()), next));
        }
        Assert.False(PlanGuard.Matches(plan, plan with { Targets = [member] }));
        Assert.False(PlanGuard.Matches(plan, plan with { AutoStart = new(true, 8) }));
        Assert.False(PlanGuard.Matches(plan, plan with { StopTimeoutSeconds = 1 }));
        Assert.False(PlanGuard.Matches(plan, plan with { ServerEpoch = Guid.NewGuid() }));
    }
}
