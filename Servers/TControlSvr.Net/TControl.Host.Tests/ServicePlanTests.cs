using FourOpen.Control.Contracts.V2;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Configuration;
using TControl.Protocol;
using TControl.Server;
using TControl.Server.Control;
using TControl.Server.Ops;
using System.Net.Http.Json;

namespace TControl.Host.Tests;

public class ServicePlanTests
{
    private sealed class Driver : IServiceController, IPlatformMonitor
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

    private ServiceActionPlan? Plan(uint id = 1, string action = "Stop", bool? enabled = null, int seconds = 0) =>
        ServicePlans.Capture(_worker, _driver, _epoch, new(true, 5), new(Guid.NewGuid(), id, action, enabled),
            DateTimeOffset.UtcNow.AddSeconds(seconds), out _);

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
        ServiceActionPlan? Capture(string action) => ServicePlans.Capture(_worker, _driver, _epoch,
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
        Assert.False(ServicePlans.Matches(plan, Capture("Stop")));
        var current = Capture("Stop")!;
        var step = Assert.Single(await ServicePlans.Begin(_worker, current, docker));
        Assert.True(step.Success);
        Assert.True(_worker.State.Services[2].ManagerControl);
        Assert.Equal(0, _driver.Stops);
        Assert.NotNull(Capture("Start"));
        Assert.Null(Capture("Stop"));
        Assert.Null(Capture("Restart"));
    }

    private sealed class ContainerHandler : HttpMessageHandler
    {
        public Guid Identity = Guid.NewGuid();
        private bool _running = true;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal($"/worldsvr/Stop/{Identity:D}", request.RequestUri!.AbsolutePath);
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
        Assert.True(ServicePlans.Conflicts(plan, Plan(2)!));
        Assert.True(ServicePlans.Conflicts(plan, Plan(0, "AutoStart", false)!));
        Assert.Equal(TimeSpan.FromSeconds(330), ServicePlans.ExecutionTimeout(plan));
        var steps = await ServicePlans.Begin(_worker, plan);
        Assert.True(steps[0].Success);
        Assert.Equal(2u, Assert.Single(steps, s => s.Persisted == false).ServiceId);
        Assert.False(_worker.State.Services[2].ManagerControl);
        Assert.Equal(Proto.SvcRunning, _worker.State.Services[2].Status);
        Assert.Null(Plan(2, "Start"));
        Assert.Null(Plan(2, "RestartPolicy", true));
        _driver.FailId = 0;
        var repair = Plan(2, "RestartPolicy", false)!;
        Assert.True(Assert.Single(await ServicePlans.Begin(_worker, repair)).Persisted);
        Assert.Equal(1, _driver.Stops);
        Assert.Null(Plan(2, "RestartPolicy", false));
        await ServicePlans.Begin(_worker, Plan(1, "Start")!);
        Assert.False(_worker.State.Services[2].ManagerControl);
        Assert.True(Assert.Single(await ServicePlans.Begin(_worker, Plan(2, "RestartPolicy", true)!)).Persisted);
    }

    [Fact]
    public async Task RejectsStaleMonitorIdentityTopologyAndAbaButIgnoresStatistics()
    {
        Assert.Null(Plan());
        await _worker.OnTickAsync();
        Assert.Null(Plan(seconds: 6));
        var plan = Plan()!;
        _worker.State.Services[2].Users++;
        Assert.True(ServicePlans.Matches(plan, Plan()));
        Assert.False(ServicePlans.Matches(plan with { ServerEpoch = Guid.NewGuid() }, Plan()));
        _worker.State.Services.Add(3, Member(3));
        Assert.False(ServicePlans.Matches(plan, Plan()));
        _worker.State.Services.Remove(3);
        _driver.Identity = Guid.NewGuid();
        Assert.False(ServicePlans.Matches(plan, Plan()));
        var map = _worker.State.Services[2];
        map.Status = Proto.SvcStopped;
        var start = Plan(2, "Start")!;
        map.Status = Proto.SvcRunning;
        map.Status = Proto.SvcStopped;
        Assert.False(ServicePlans.Matches(start, Plan(2, "Start")));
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
