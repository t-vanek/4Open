using FourOpen.Orchestrator.Planning;
using FourOpen.Orchestrator.Contracts.V2;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Configuration;
using FourOpen.Orchestrator.Protocol;
using FourOpen.Orchestrator.Core;
using FourOpen.Orchestrator.Core.Control;
using FourOpen.Orchestrator.Core.Ops;
using System.Net.Http.Json;

namespace FourOpen.Orchestrator.Host.Tests;

public class ServicePlanTests
{
    internal sealed class Driver : IServiceController, IPlatformMonitor
    {
        public Guid Identity = Guid.NewGuid();
        public uint FailId = 2;
        public int Stops;
        public bool Start(ServiceInstance s) => true;
        public Task<bool> StopAsync(ServiceInstance s, CancellationToken token = default)
        {
            Stops++;
            return Task.FromResult(true);
        }
        public uint? GetStatus(ServiceInstance s) => s.Status;
        public Guid? GetProcessIdentity(ServiceInstance s) => s.Status is Proto.SvcRunning or Proto.SvcStopPending ? Identity : null;
        public PlatformSample? Sample(byte machineId) => null;
        public void SetRestartIntent(ServiceInstance s, bool enabled)
        {
            if (s.Id == FailId) throw new IOException();
        }
    }

    private readonly Driver _driver = new();
    private readonly Guid _epoch = Guid.NewGuid();
    private readonly ControlService _worker;
    private static ServiceInstance Member(uint id) => new()
    {
        Id = id, Group = new() { GroupId = 1 }, Status = Proto.SvcRunning, ManagerControl = true,
        SvrType = new() { Type = id == 1 ? Proto.SVRGRP_WORLDSVR : Proto.SVRGRP_MAPSVR },
        Process = new() { StopTimeoutSeconds = 300 }
    };

    public ServicePlanTests()
    {
        _worker = new(new(), null, NullLogger<ControlService>.Instance, _driver, _driver, null!);
        _worker.State.Services.Add(1, Member(1));
        _worker.State.Services.Add(2, Member(2));
    }

    private static ServiceActionPlan? CapturePlan(ControlService worker, IServiceController processes, Guid epoch,
        AutoStartSetting setting, ServiceActionQuery query, DateTimeOffset now, out string error, DockerControl? docker = null)
    {
        var result = new ServicePlanReader(processes, docker).Read(worker, epoch, setting, query, now).Decide(Guid.NewGuid());
        error = result.Error;
        return result.Plan;
    }

    private ServiceActionPlan? Plan(uint id = 1, string action = "Stop", bool? enabled = null, int seconds = 0) =>
        CapturePlan(_worker, _driver, _epoch, new(true, 5), new(Guid.NewGuid(), id, action, enabled),
            DateTimeOffset.UtcNow.AddSeconds(seconds), out _);

    [Theory]
    [InlineData("Start")]
    [InlineData("Stop")]
    [InlineData("Restart")]
    [InlineData("RestartPolicy")]
    [InlineData("Reconnect")]
    public async Task AgentObserverHasNoOperations(string action)
    {
        await _worker.OnTickAsync();
        _worker.State.Services[1281] = new ServiceInstance { Id = 1281, ObservationOnly = true };
        Assert.Null(CapturePlan(_worker, _driver, _epoch, new(true, 5),
            new(Guid.NewGuid(), 1281, action, null), DateTimeOffset.UtcNow, out var error));
        Assert.Equal("NotManaged", error);
    }

    [Theory]
    [InlineData("Stop", 0, 1, false)]
    [InlineData("Stop", 0, null, false)]
    [InlineData("Stop", 125, null, false)]
    [InlineData("Stop", 125, 200, true)]
    [InlineData("Stop", 125, 0, true)]
    [InlineData("Stop", null, null, true)]
    [InlineData("Stop", null, 2, true)]
    [InlineData("Restart", 0, 200, false)]
    [InlineData("Restart", 125, null, false)]
    [InlineData("Restart", 0, 0, true)]
    [InlineData("Restart", 125, 200, true)]
    [InlineData("Reconnect", 0, 1, true)]
    [InlineData("RestartPolicy", 1, null, true)]
    public async Task RecheckImpactForEveryTargetBeforeDispatch(string action, int? before, int? after, bool valid)
    {
        await _worker.OnTickAsync();
        var plan = Plan()!;
        ServiceActionPlan WithCount(int? count) => plan with
        {
            Action = action,
            Targets = plan.Targets.Select(t => t.ServiceId == 2 ? t with
            {
                Users = (uint?)count, MeasuredAtUtc = count == null ? null : DateTimeOffset.UtcNow
            } : t).ToArray()
        };
        Assert.Equal(valid, PlanGuard.Matches(WithCount(before), WithCount(after)));
    }

    [Fact]
    public async Task DockerWorldAffectsOnlyItsContainerAndReplacementInvalidatesThePlan()
    {
        var handler = new ContainerHandler();
        using var docker = new DockerControl(TimeProvider.System, new HttpClient(handler) { BaseAddress = new("http://localhost/") });
        var world = new ServiceInstance
        {
            Id = 1, Group = new() { GroupId = 1 }, Name = "TWORLD_GSP", ServerId = 1,
            Machine = new() { Name = "worldsvr" }, SvrType = new() { Type = Proto.SVRGRP_WORLDSVR }
        };
        _worker.State.Services[1] = world;
        await _worker.OnTickAsync();
        ServiceActionPlan? Capture(string action) => CapturePlan(_worker, _driver, _epoch,
            new(true, 5), new(Guid.NewGuid(), world.Id, action), DateTimeOffset.UtcNow, out _, docker);
        Assert.Null(Capture("Stop"));
        await docker.Poll("worldsvr", default);
        Assert.Null(Capture("Start"));
        Assert.Null(Capture("RestartPolicy"));
        Assert.NotNull(Capture("Restart"));
        Assert.Null(Plan(2, "Restart"));
        var plan = Capture("Stop")!;
        Assert.False(plan.WholeGroup);
        Assert.Equal("worldsvr", Assert.Single(plan.Targets).Container);
        handler.Identity = Guid.NewGuid();
        await docker.Poll("worldsvr", default);
        Assert.False(PlanGuard.Matches(plan, Capture("Stop")));
        var current = Capture("Stop")!;
        var step = Assert.Single(await ServiceExecution.Begin(_worker, current, docker));
        Assert.True(step.Success);
        Assert.True(_worker.State.Services[2].ManagerControl);
        Assert.Equal(0, _driver.Stops);
        Assert.NotNull(Capture("Start"));
        Assert.Null(Capture("Stop"));
        Assert.Null(Capture("Restart"));
    }

    [Theory]
    [InlineData(2, "loginsvr", "TLOGIN_GSP", ServiceActivity.Connections)]
    [InlineData(5, "patchsvr", "TPATCH_GSP", ServiceActivity.Connections)]
    [InlineData(7, "logsvr", "TLOG_GSP", ServiceActivity.LogEvents)]
    public async Task GlobalDockerOperationsAreIsolated(byte type, string name, string label, ServiceActivity activity)
    {
        var handler = new ContainerHandler(name);
        using var docker = new DockerControl(TimeProvider.System, new HttpClient(handler) { BaseAddress = new("http://localhost/") });
        ServiceInstance Instance(byte group) => new()
        {
            Id = Proto.MakeSvrId(group, type, 1), Group = new() { GroupId = group }, ServerId = 1, Name = label,
            Machine = new() { Name = name }, SvrType = new() { Type = type }
        };
        var service = Instance(0);
        _worker.State.Services.Add(service.Id, service);
        await _worker.OnTickAsync();
        await docker.Poll(name, default);
        Assert.Null(docker.Read(Instance(1)));
        ServiceActionPlan? Capture(string action) => CapturePlan(_worker, _driver, _epoch,
            new(true, 5), new(Guid.NewGuid(), service.Id, action), DateTimeOffset.UtcNow, out _, docker);
        var plan = Capture("Stop")!;
        var target = Assert.Single(plan.Targets);
        Assert.Equal(name, target.Container);
        Assert.Equal(activity, target.Activity);
        Assert.False(plan.WholeGroup);
        Assert.NotNull(Capture("Restart"));
        Assert.Null(Capture("Start"));
        Assert.Null(Capture("RestartPolicy"));
        if (activity == ServiceActivity.Connections)
        {
            var empty = plan with { Targets = [target with { Connections = 0 }] };
            Assert.False(PlanGuard.Matches(empty, plan));
            Assert.False(PlanGuard.Matches(empty, plan with { Targets = [target with { Connections = 1 }] }));
        }
        Assert.True(Assert.Single(await ServiceExecution.Begin(_worker, plan, docker)).Success);
        Assert.NotNull(Capture("Start"));
        Assert.True(_worker.State.Services[1].ManagerControl);
    }

    private sealed class ContainerHandler(string name = "worldsvr") : HttpMessageHandler
    {
        public Guid Identity = Guid.NewGuid();
        private bool _running = true;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal($"/{name}/Stop/{Identity:D}", request.RequestUri!.AbsolutePath);
                Identity = Guid.NewGuid();
                _running = false;
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NoContent));
            }
            return Task.FromResult(new HttpResponseMessage { Content = JsonContent.Create(new { Identity, Running = _running }) });
        }
    }

    [Fact]
    public async Task WorldSuppressionAndPersistenceRepairAreSeparateEffects()
    {
        await _worker.OnTickAsync();
        var plan = Plan()!;
        Assert.True(plan.WholeGroup);
        Assert.Equal(2, plan.Targets.Length);
        Assert.True(PlanGuard.Conflicts(plan, Plan(2)!));
        Assert.True(PlanGuard.Conflicts(plan, Plan(0, "AutoStart", false)!));
        Assert.Equal(TimeSpan.FromSeconds(330), ServiceExecution.ExecutionTimeout(plan));
        var steps = await ServiceExecution.Begin(_worker, plan);
        Assert.True(steps[0].Success);
        Assert.Equal(2u, Assert.Single(steps, s => s.Persisted == false).ServiceId);
        Assert.False(_worker.State.Services[2].ManagerControl);
        Assert.Equal(Proto.SvcRunning, _worker.State.Services[2].Status);
        Assert.Null(Plan(2, "Start"));
        Assert.Null(Plan(2, "RestartPolicy", true));
        _driver.FailId = 0;
        var repair = Plan(2, "RestartPolicy", false)!;
        Assert.True(Assert.Single(await ServiceExecution.Begin(_worker, repair)).Persisted);
        Assert.Equal(1, _driver.Stops);
        Assert.Null(Plan(2, "RestartPolicy", false));
        await ServiceExecution.Begin(_worker, Plan(1, "Start")!);
        Assert.False(_worker.State.Services[2].ManagerControl);
        Assert.True(Assert.Single(await ServiceExecution.Begin(_worker, Plan(2, "RestartPolicy", true)!)).Persisted);
    }

    [Fact]
    public async Task RejectsStaleMonitorIdentityTopologyAndAbaButIgnoresStatistics()
    {
        Assert.Null(Plan());
        await _worker.OnTickAsync();
        Assert.Null(Plan(seconds: 6));
        var plan = Plan()!;
        _worker.State.Services[2].Users++;
        Assert.True(PlanGuard.Matches(plan, Plan()));
        Assert.False(PlanGuard.Matches(plan with { ServerEpoch = Guid.NewGuid() }, Plan()));
        _worker.State.Services.Add(3, Member(3));
        Assert.False(PlanGuard.Matches(plan, Plan()));
        _worker.State.Services.Remove(3);
        _driver.Identity = Guid.NewGuid();
        Assert.False(PlanGuard.Matches(plan, Plan()));
        var map = _worker.State.Services[2];
        map.Status = Proto.SvcStopped;
        var start = Plan(2, "Start")!;
        map.Status = Proto.SvcRunning;
        map.Status = Proto.SvcStopped;
        Assert.False(PlanGuard.Matches(start, Plan(2, "Start")));
        Assert.Equal(0, _driver.Stops);
    }

    [Fact]
    public void GroupRestrictionsAreIndependentAndExcludeGlobalChanges()
    {
        var op = new Operator(Guid.NewGuid(), 1, Guid.NewGuid());
        var policy = new AccessPolicy(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ServiceGroups:Roles:1"] = "1,2", [$"ServiceGroups:Operators:{op.Id:D}"] = "2,3"
        }).Build());
        Assert.False(policy.AllowsServiceGroup(op, null));
        Assert.Equal(new byte[] { 2 }, policy.ServiceGroups(op));
        Assert.False(policy.AllowsServiceGroup(op, 1));
        Assert.True(policy.AllowsServiceGroup(op, 2));
        Assert.False(policy.AllowsServiceGroup(op, 3));
        Assert.True(policy.InGroup(op, 3));
    }

    [Theory]
    [InlineData("", null)]
    [InlineData(null, "invalid,256")]
    [InlineData("1", "2")]
    public void EmptyServiceScopeNeverGrantsGlobalOrGroupAccess(string? role, string? personal)
    {
        var op = new Operator(Guid.NewGuid(), 1, Guid.NewGuid());
        var policy = new AccessPolicy(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ServiceGroups:Roles:1"] = role, [$"ServiceGroups:Operators:{op.Id:D}"] = personal
        }).Build());
        Assert.Empty(policy.ServiceGroups(op)!);
        Assert.False(policy.AllowsServiceGroup(op, null));
        Assert.False(policy.AllowsServiceGroup(op, 1));
        Assert.False(policy.AllowsServiceGroup(op, 2));
    }
}
