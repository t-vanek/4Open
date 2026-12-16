extern alias DockerHelper;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using FourOpen.Agent.Contracts;
using FourOpen.Agent.Worker;
using FourOpen.Orchestrator.Contracts.V2;
using FourOpen.Orchestrator.Core;
using Microsoft.AspNetCore.SignalR;
using static FourOpen.Orchestrator.Contracts.V2.InstanceServiceKind;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed class ServiceObservationTests
{
    internal sealed class FakeDocker : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var name = request.RequestUri!.Segments[^2].TrimEnd('/').Substring("4open-".Length);
            Assert.Contains(name, new[] { "worldsvr", "mapsvr", "mapsvr-1-2", "loginsvr", "logsvr", "patchsvr" });
            Assert.Equal($"/v1.45/containers/4open-{name}/json", request.RequestUri.PathAndQuery);
            return Task.FromResult(name == "logsvr" ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : DockerControlTests.Container(name == "mapsvr-1-2" ? "exited" : "running", service: name, name: name));
        }
    }

    [Theory]
    [InlineData(0, 3, 1, null)]
    [InlineData(1, 7, 1, null)]
    [InlineData(1, 4, 0, null)]
    [InlineData(1, 1, 1, null)]
    [InlineData(0, 5, 2, null)]
    [InlineData(0, 2, 1, "loginsvr")]
    [InlineData(0, 7, 2, "logsvr-0-2")]
    [InlineData(2, 3, 1, "worldsvr-2-1")]
    [InlineData(1, 4, 2, "mapsvr-1-2")]
    public void ObserverNamesAreConstrainedAndNeverExpandControl(byte group, byte kind, byte id, string? name)
    {
        var address = AgentProtocol.Address(group, kind, id);
        Assert.Equal(name, DockerHelper::FourOpen.Containers.ContainerWire.ObserverService(address));
        if (name?.Contains('-') == true) Assert.DoesNotContain(name, DockerHelper::FourOpen.Containers.ContainerWire.Services);
    }

    [Fact]
    public async Task ObserverExposesOnlyReadsAndIsolatesSlowOrMalformedResponses()
    {
        if (!OperatingSystem.IsLinux()) return;
        var folder = Directory.CreateTempSubdirectory("observe-");
        try
        {
            var socket = Path.Combine(folder.FullName, "test.sock");
            var builder = WebApplication.CreateSlimBuilder([]);
            builder.WebHost.ConfigureKestrel(k => k.ListenUnixSocket(socket));
            await using var app = builder.Build();
            using var docker = new HttpClient(new FakeDocker()) { BaseAddress = new("http://localhost/") };
            DockerHelper::DockerRoutes.Map(app, new(docker, "4open"), true, true);
            app.MapGet("/observe/513", async (CancellationToken token) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(15), token);
                return Results.NotFound();
            });
            app.MapGet("/observe/1793", () => Results.Json(new { identity = Guid.NewGuid() }));
            await app.StartAsync();
            using var local = DockerHelper::FourOpen.Containers.ContainerWire.Connect(socket);
            using var write = await local.PostAsync($"mapsvr/stop/{Guid.NewGuid()}", null);
            Assert.Equal(HttpStatusCode.NotFound, write.StatusCode);
            using var unknown = await local.GetAsync("observe/257");
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            using var monitor = new PatchMonitor(socket);
            var id = Guid.NewGuid();
            var session = new AgentSession(Guid.NewGuid(), Guid.NewGuid(), 1, 2000, 10000)
            {
                Registration = new(Guid.NewGuid(), "lab", 1, id),
                Assignments = [new(id, 1281), new(Guid.NewGuid(), 513), new(Guid.NewGuid(), 1793)]
            };
            var readings = await monitor.Collect(session, default).WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Equal(ObservedState.Running, readings[0].State);
            Assert.Equal(ObservedState.Unknown, readings[1].State);
            Assert.Equal(ObservedState.Unknown, readings[2].State);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => monitor.Collect(session, new CancellationToken(true)));
            await app.StopAsync();
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task MalformedAssignmentsNeverReachObserver()
    {
        using var monitor = new PatchMonitor("/not-a-socket");
        var id = Guid.NewGuid();
        var session = new AgentSession(Guid.NewGuid(), Guid.NewGuid(), 1, 2000, 10000)
            { Registration = new(Guid.NewGuid(), "lab", 1, id) };
        var patch = new ServiceAssignment(id, AgentProtocol.Patch);
        foreach (var list in new ServiceAssignment[][] { [], [patch, patch], [patch, new(id, 513)],
            [new(Guid.NewGuid(), 1281)], [patch, new(Guid.NewGuid(), 0xfffffffe)], [patch, new(Guid.Empty, 513)] })
            await Assert.ThrowsAsync<InvalidDataException>(() => monitor.Collect(session with { Assignments = list }, default));
    }

    [Fact]
    public void CtRoutesCannotBeSharedBetweenInstances()
    {
        var options = new AgentOptions { EnvironmentId = "lab", Nodes =
            [new(Guid.NewGuid(), "A", 1) { Services = [new(Patch, 0, 1), new(Login, 0, 1) { Ct = new(0, 1) }] },
             new(Guid.NewGuid(), "B", 2) { Services = [new(Patch, 0, 1), new(Login, 0, 1) { Ct = new(0, 1) }] }] };
        var control = new ControlServerOptions { ConfiguredServersOnly = true };
        foreach (var (type, number) in new (byte, byte)[] { (5, 1), (5, 2), (2, 1) })
            control.Servers.Add(new() { Group = 0, Type = type, ServerId = number, MonitorChannel = true,
                PeerTls = new(), Host = $"server-{type}-{number}.lab", Port = 3717 });
        Assert.Throws<InvalidOperationException>(() => options.BindPatch(control));
        options.Nodes = [options.Nodes[0]];
        options.BindPatch(control);
        Assert.Contains(513u, control.ObservedServices);
        control.Servers.Last().PeerTls = null;
        Assert.Throws<InvalidOperationException>(() => options.BindPatch(control));
    }

    [Fact]
    public void WorldRegistrationUsesOnlyCurrentSamplesAndExplicitLocalRoutes()
    {
        var options = new AgentOptions { EnvironmentId = "lab", NodeId = Guid.NewGuid(), NodeName = "A",
            Services = [new(Patch, 0, 1), new(Login, 0, 1), new(World, 1, 1) { Ct = new(8, 2) },
                new(Map, 1, 2) { Ct = new(8, 4) }] };
        var sessions = new AgentSessions(options, TimeProvider.System);
        var now = DateTimeOffset.UtcNow;
        var world = new Service(AgentProtocol.Address(8, 3, 2), 8, 3, 2, 7, "World", 0, "Connected")
            { AgentObserved = true, ConnectedAtUtc = now.AddMinutes(-3), LinkGeneration = 2 };
        var map = new Service(AgentProtocol.Address(8, 4, 4), 8, 4, 4, 7, "Map", 0, "Disconnected") { AgentObserved = true };
        var epoch = Guid.NewGuid();
        var sample = new ServiceSample(world.Id, now, 0, 0, 0, 0, null, 15, 0, null)
            { LinkGeneration = 2, RegisteredMaps = [new(2, 28, 1)] };
        var worldId = Guid.NewGuid();
        var inventory = new InstanceInventory(options.NodeId, "lab", "A", 1, [
            new(Guid.NewGuid(), Login, 0, 1, "Login", null, true),
            new(worldId, World, 1, 1, "World", null, true),
            new(Guid.NewGuid(), Map, 1, 2, "Map", worldId, true)]);
        InstanceService[] Read(ServiceSample observation, Service target)
        {
            var raw = new Snapshot(new(epoch, 0), new(false, 0), [], [], [], [world, target],
                new(epoch, 1, [observation], []));
            var state = InstanceMonitoring.Project(options, sessions, raw);
            Assert.Equal(AgentProtocol.Address(1, 3, 1), Assert.Single(state.Latest.Services).ServiceId);
            Assert.All(state.Services, s => Assert.Equal(ServiceActions.None, s.Binding!.Actions));
            Assert.Empty(InstanceMonitoring.Filter(state, [0]).Latest.Services);
            Assert.True(RealmReader.Visible(state,[1],1));
            Assert.False(RealmReader.Visible(state,[0],1));
            Assert.False(RealmReader.Visible(state,null,8));
            Assert.False(RealmReader.Visible(state,null,0));
            return InstanceMonitoring.Measure(inventory, state, now).Services;
        }
        var result = Read(sample, map);
        Assert.Equal(ControlChannelState.NotConfigured, result[0].Measurement!.Channel);
        Assert.Equal(ControlChannelState.Current, result[1].Measurement!.Channel);
        Assert.Equal(ControlChannelState.Disconnected, result[2].Measurement!.Channel);
        Assert.Equal(MapLinkState.Registered, result[2].Measurement!.Registration);
        Assert.Equal(28u, result[2].Measurement!.RegisteredPlayers);
        Assert.Equal(MapLinkState.Missing, Read(sample with { RegisteredMaps = [] }, map)[2].Measurement!.Registration);
        Assert.Equal(MapLinkState.Unknown, Read(sample with { LinkGeneration = 1 }, map)[2].Measurement!.Registration);
        Assert.Equal(MapLinkState.Unknown, Read(sample with { ReceivedAt = now.AddSeconds(-6) }, map)[2].Measurement!.Registration);
        Assert.Equal(MapLinkState.Unknown, Read(sample, map with { ConnectedAtUtc = now })[2].Measurement!.Registration);
        Assert.Equal(ControlChannelState.Stale, Read(sample with { ReceivedAt = now.AddMinutes(-2) }, map)[1].Measurement!.Channel);
    }
}

public sealed partial class AgentTests
{
    [Fact]
    public void ServiceFramesAreAtomicBoundedAndExpireIndividually()
    {
        var registry = new AgentSessions(_options, _time);
        var hello = Hello with { SupportsRegistration = true, SupportsInventory = true };
        var registration = new AgentRegistration(hello.NodeId, hello.EnvironmentId, 1, Guid.NewGuid());
        var login = Guid.NewGuid();
        registry.Update(Binding(), true, registration, [new(registration.PatchId, 1281), new(login, 513)]);
        var session = registry.Open(hello, Guid.NewGuid(), "a", "pin", DateTimeOffset.MaxValue, () => { });
        Assert.Equal(2, session.Assignments!.Length);
        var patch = new ServiceReading(1281, ObservedState.Running, Guid.NewGuid(), 0) { RegisteredId = registration.PatchId };
        var other = new ServiceReading(513, ObservedState.Stopped, Guid.NewGuid(), 900) { RegisteredId = login };
        var frame = Frame(session, 1) with { Registration = registration, Services = [other, patch] };
        foreach (var readings in new ServiceReading[][] { [patch], [patch, patch], [other, other], [patch, null!],
            [patch, other with { RegisteredId = registration.PatchId }], [patch, other with { ServiceId = 514 }],
            [patch, other with { SampleAgeMs = AgentProtocol.FreshMs }], [patch, other with { InstanceIdentity = null }] })
            Assert.Throws<HubException>(() => registry.Report("a", frame with { Services = readings }));
        Assert.Equal(AgentLink.Synchronizing, registry.Read().Link);
        registry.Report("a", frame);
        Assert.Equal(AgentProcess.Stopped, registry.ReadServices()[513].Process);
        _time.Millis = 4200;
        Assert.Equal(AgentProcess.Running, registry.Read().Process);
        Assert.Equal(AgentLink.Delayed, registry.ReadServices()[513].Link);
        Assert.Equal(AgentProcess.Unknown, registry.ReadServices()[513].Process);
        _time.Millis = 10001;
        Assert.All(registry.ReadServices().Values, report => Assert.Equal(AgentLink.Offline, report.Link));
    }
}
