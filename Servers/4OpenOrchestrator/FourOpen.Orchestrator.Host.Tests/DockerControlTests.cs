extern alias DockerHelper;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using FourOpen.Orchestrator.Protocol;
using FourOpen.Orchestrator.Core.Control;
using Engine = DockerHelper::FourOpen.Containers.Engine;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed class DockerControlTests
{
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls.Add(request.Method + " " + request.RequestUri!.PathAndQuery);
            return Task.FromResult(reply(request));
        }
    }

    private static HttpClient Client(Handler handler) => new(handler) { BaseAddress = new("http://localhost/") };
    private static readonly string Id = new('a', 64);
    internal static HttpResponseMessage Container(string status, string project = "4open",
        string service = "worldsvr", string started = "a", string oneoff = "False", string name = "worldsvr", string? containerId = null) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new
        {
            Id = containerId ?? Id, Name = "/4open-" + name,
            Config = new { Labels = new Dictionary<string, string>
            {
                ["com.docker.compose.project"] = project, ["com.docker.compose.service"] = service,
                ["com.docker.compose.oneoff"] = oneoff
            } },
            State = new { Status = status, StartedAt = started, FinishedAt = "b" }
        }, options: new System.Text.Json.JsonSerializerOptions())
    };

    [Theory]
    [InlineData(0x201, "loginsvr")]
    [InlineData(0x501, "patchsvr")]
    [InlineData(0x701, "logsvr")]
    [InlineData(0x10301, "worldsvr")]
    [InlineData(0x20402, "mapsvr-2-2")]
    public async Task ControlMapsOnlyTheAssignedService(int address, string service)
    {
        bool changed = false;
        var handler = new Handler(req =>
        {
            if (req.Method == HttpMethod.Get)
            {
                Assert.EndsWith($"/4open-{service}/json", req.RequestUri!.AbsolutePath);
                return Container("running", "4open", service, changed ? "b" : "a", name: service);
            }
            Assert.EndsWith($"/{Id}/restart?t=-1", req.RequestUri!.PathAndQuery);
            changed = true;
            return new(HttpStatusCode.NoContent);
        });
        using var client = Client(handler);
        var engine = new Engine(client, "4open");
        var identity = (await engine.Observe((uint)address, default))!.State.Identity;
        Assert.Equal(204, await engine.ChangeAssigned((uint)address, "Restart", identity, long.MaxValue, default));
        Assert.True(changed);
    }

    [Fact]
    public async Task AssignedControlRejectsUnknownAddressExpiredDeadlineOrChangedContainerBeforePost()
    {
        var handler = new Handler(_ => Container("running", "4open", "mapsvr-1-2", name: "mapsvr-1-2"));
        using var client = Client(handler);
        var engine = new Engine(client, "4open");
        const uint map = 0x10402;
        var identity = (await engine.Observe(map, default))!.State.Identity;
        Assert.Equal(409, await engine.ChangeAssigned(0, "Restart", identity, long.MaxValue, default));
        Assert.Equal(409, await engine.ChangeAssigned(map, "Restart", identity, 1, default));
        Assert.Equal(409, await engine.ChangeAssigned(map, "Restart", Guid.NewGuid(), long.MaxValue, default));
        Assert.Equal(409, await engine.ChangeAssigned(map, "Kill", identity, long.MaxValue, default));
        Assert.All(handler.Calls, call => Assert.StartsWith("GET ", call));
    }

    [Theory]
    [InlineData("Start", "exited", "running", "start")]
    [InlineData("Stop", "running", "exited", "stop?t=-1")]
    [InlineData("Restart", "running", "running", "restart?t=-1")]
    public async Task EffectUsesOnlyTheVerifiedFullIdAndChecksTheNewState(
        string action, string before, string after, string command)
    {
        bool changed = false;
        var handler = new Handler(req =>
        {
            if (req.Method == HttpMethod.Get) return changed ? Container(after, started: "c") : Container(before);
            changed = true;
            return new(HttpStatusCode.NoContent);
        });
        using var client = Client(handler);
        var engine = new Engine(client, "4open");
        var target = await engine.Inspect("worldsvr", default);
        Assert.Equal(204, await engine.Change("worldsvr", action, target!.State.Identity, default));
        Assert.Equal(409, await engine.Change("worldsvr", action, target.State.Identity, default));
        Assert.Equal($"POST /v1.45/containers/{Id}/{command}", Assert.Single(handler.Calls, c => c.StartsWith("POST")));
    }

    [Fact]
    public async Task RefusesOtherServicesAndDoesNotForwardArbitraryCommands()
    {
        var handler = new Handler(_ => throw new InvalidOperationException());
        using var client = Client(handler);
        var engine = new Engine(client, "4open");
        foreach (var name in new[] { "controlsvr", "mssql", "araz-worldsvr", "login", "LOGINSVR", "control-helper", "../mapsvr", Id })
            Assert.Null(await engine.Inspect(name, default));
        Assert.Equal(409, await engine.Change("mapsvr", "Kill", Guid.NewGuid(), default));
        Assert.Empty(handler.Calls);
    }

    [Theory]
    [InlineData("araz", "worldsvr", "running", "False")]
    [InlineData("4open", "mapsvr", "running", "False")]
    [InlineData("4open", "worldsvr", "running", "True")]
    [InlineData("4open", "worldsvr", "paused", "False")]
    [InlineData("4open", "worldsvr", "restarting", "False")]
    public async Task RejectsWrongOwnerAndAmbiguousStates(string project, string service, string state, string oneoff)
    {
        using var client = Client(new Handler(_ => Container(state, project, service, oneoff: oneoff)));
        Assert.Null(await new Engine(client, "4open").Inspect("worldsvr", default));
    }

    [Theory]
    [InlineData("services.start", false)]
    [InlineData("services.stop", false)]
    [InlineData("services.restart-policy.write", false)]
    [InlineData("services.start,services.stop", true)]
    public void RestartRequiresBothPermissions(string grants, bool authorized)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["Permissions:1"] = "services.read," + grants;
        Assert.Equal(authorized, new AccessPolicy(config).CanService(new(Guid.NewGuid(), 1, Guid.NewGuid()), "Restart"));
    }

    [Theory]
    [InlineData("loginsvr")]
    [InlineData("patchsvr")]
    [InlineData("logsvr")]
    public async Task GlobalServiceRequiresMatchingNameAndComposeOwnership(string service)
    {
        using var client = Client(new Handler(_ => Container("running", service: service, name: service)));
        var engine = new Engine(client, "4open");
        Assert.NotNull(await engine.Inspect(service, default));
        Assert.Null(await engine.Inspect("worldsvr", default));
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["ServiceGroups:Roles:1"] = "1";
        var policy = new AccessPolicy(config);
        var op = new Operator(Guid.NewGuid(), 1, Guid.NewGuid());
        Assert.False(policy.AllowsServiceGroup(op, 0));
        config["ServiceGroups:Roles:1"] = "0,1";
        Assert.True(policy.AllowsServiceGroup(op, 0));
        Assert.False(policy.InGroup(op, 0));
    }

    private sealed class Clock : TimeProvider
    {
        internal long Now;
        public override long GetTimestamp() => Now;
        public override long TimestampFrequency => 1;
    }

    [Fact]
    public async Task ExpiredOrFailedStatusCannotOfferProcessActions()
    {
        var clock = new Clock();
        bool available = true;
        var id = Guid.NewGuid();
        var handler = new Handler(_ => available
            ? new(HttpStatusCode.OK) { Content = JsonContent.Create(new { Identity = id, Running = true }) }
            : new(HttpStatusCode.NotFound));
        using var control = new DockerControl(clock, Client(handler));
        ServiceInstance Map(byte group) => new()
        {
            Name = "TMAP_GSP", Group = new() { GroupId = group }, ServerId = 1,
            SvrType = new() { Type = Proto.SVRGRP_MAPSVR }, Machine = new() { Name = "mapsvr" }
        };
        var map = Map(1);
        Assert.Null(control.Read(Map(2)));
        Assert.Null(control.Read(map)!.Identity);
        await control.Poll("mapsvr", default);
        Assert.Equal(id, control.Read(map)!.Identity);
        clock.Now += 5;
        Assert.Equal(Proto.SvcCannotControl, control.Read(map)!.Status);
        await control.Poll("mapsvr", default);
        available = false;
        await control.Poll("mapsvr", default);
        Assert.Null(control.Read(map)!.Identity);
    }
}
