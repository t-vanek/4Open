extern alias DockerHelper;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FourOpen.Agent.Contracts;
using FourOpen.Agent.Worker;
using FourOpen.Orchestrator.Contracts.V2;
using FourOpen.Orchestrator.Core;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed partial class AgentTests
{
    private sealed class Clock : TimeProvider
    {
        public long Millis;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Millis;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMilliseconds(Millis);
    }

    private readonly Clock _time = new();
    private readonly AgentOptions _options = new() { EnvironmentId = "lab", NodeId = Guid.NewGuid(), NodeName = "P01" };
    private AgentHello Hello => new(1, "lab", _options.NodeId, Guid.NewGuid(), "0.5.0");
    private AgentBinding Binding(string pin = "pin") =>
        new() { NodeId = _options.NodeId, EnvironmentId = "lab", ServiceId = 1281, Fingerprint = pin, Revision = 1 };
    private static AgentFrame Frame(AgentSession session, long sequence) =>
        new(session.SessionId, session.BindingRevision, sequence, [new(1281, ObservedState.Running, Guid.NewGuid(), 100)]);

    [Fact]
    public void AssignmentIsBoundToTheInstallationRevisionAndPatchIdentity()
    {
        var registry = new AgentSessions(_options, _time);
        var hello = Hello with { SupportsRegistration = true };
        var registration = new AgentRegistration(hello.NodeId, hello.EnvironmentId, 3, Guid.NewGuid());
        Assert.True(registration.Matches(hello));
        Assert.False(registration.Matches(hello with { NodeId = Guid.NewGuid() }));
        Assert.False(registration.Matches(hello with { EnvironmentId = "other" }));
        registry.Update(Binding(), true, registration);
        var dropped = false;
        var session = registry.Open(hello, Guid.NewGuid(), "a", "pin", DateTimeOffset.MaxValue, () => dropped = true);
        Assert.Equal(registration, session.Registration);
        var frame = Frame(session, 1);
        Assert.Throws<HubException>(() => registry.Report("a", frame));
        Assert.Throws<HubException>(() => registry.Report("a", frame with { Registration = registration with { Revision = 2 } }));
        Assert.Throws<HubException>(() => registry.Report("a", frame with { Registration = registration with { PatchId = Guid.NewGuid() } }));
        registry.Report("a", frame with { Registration = registration });
        registry.Update(Binding(), true, registration with { Revision = 4 });
        Assert.True(dropped);
        Assert.Equal(AgentLink.Offline, registry.Read().Link);
        var legacy = registry.Open(Hello, Guid.NewGuid(), "b", "pin", DateTimeOffset.MaxValue, () => { });
        Assert.Null(legacy.Registration);
        registry.Report("b", Frame(legacy, 1));
    }

    [Fact]
    public void ExpiryDiscardsStateAndRequiresANewSession()
    {
        var registry = new AgentSessions(_options, _time);
        var epoch = Guid.NewGuid();
        int dropped = 0;
        AgentSession Open(string id) => registry.Open(Hello, epoch, id, "pin", DateTimeOffset.MaxValue, () => dropped++);
        Assert.Throws<HubException>(() => Open("a"));
        registry.Update(Binding(), true);
        var first = Open("a");
        Assert.Equal(AgentLink.Synchronizing, registry.Read().Link);
        Assert.Throws<HubException>(() => Open("b"));
        registry.Report("a", Frame(first, 1));
        Assert.Equal(AgentProcess.Running, registry.Read().Process);
        _time.Millis = 4900;
        Assert.Equal(AgentLink.Delayed, registry.Read().Link);
        Assert.Equal(AgentProcess.Unknown, registry.Read().Process);
        _time.Millis = 10000;
        Assert.Equal(AgentLink.Offline, registry.Read().Link);
        Assert.Equal(1, dropped);
        var second = Open("b");
        registry.Close("a");
        Assert.NotEqual(first.SessionId, second.SessionId);
        Assert.Throws<HubException>(() => registry.Report("b", Frame(first, 2)));
        registry.Report("b", Frame(second, 1));
        registry.Update(null, false);
        Assert.Equal(2, dropped);
        Assert.Equal(AgentLink.Unverified, registry.Read().Link);
        Assert.Throws<HubException>(() => Open("b"));
    }

    [Fact]
    public void UnassignedOrRepeatedFramesNeverRefreshTheLease()
    {
        var registry = new AgentSessions(_options, _time);
        registry.Update(Binding(), true);
        AgentSession Open(AgentHello hello) => registry.Open(hello, Guid.NewGuid(), "a", "pin", DateTimeOffset.MaxValue, () => {});
        Assert.Throws<HubException>(() => Open(Hello with { EnvironmentId = "prod" }));
        Assert.Throws<HubException>(() => Open(Hello with { NodeId = Guid.NewGuid() }));
        Assert.Throws<HubException>(() => Open(Hello with { ProtocolVersion = 2 }));
        var session = Open(Hello);
        registry.Report("a", Frame(session, 1));
        var frame = Frame(session, 2);
        _time.Millis = 4000;
        Assert.Throws<HubException>(() => registry.Report("b", frame));
        foreach (var invalid in new[] {
            frame with { Sequence = 1 }, frame with { BindingRevision = 0 }, frame with { Services = [] },
            frame with { Services = [frame.Services[0], frame.Services[0]] },
            frame with { Services = [frame.Services[0] with { ServiceId = 513 }] },
            frame with { Services = [frame.Services[0] with { SampleAgeMs = 5000 }] },
            frame with { Services = [frame.Services[0] with { InstanceIdentity = null }] } })
            Assert.Throws<HubException>(() => registry.Report("a", invalid));
        _time.Millis = 5100;
        Assert.Equal(AgentLink.Delayed, registry.Read().Link);
    }

    [Fact]
    public void InvalidTopologyOrLocalOwnerIsRejected()
    {
        var options = new ControlServerOptions { ConfiguredServersOnly = true };
        Assert.Throws<InvalidOperationException>(() => _options.BindPatch(options));
        var patch = new ConfiguredServer { Group = 0, Type = 5, Host = "patch.lab", PeerTls = new(), MonitorChannel = true };
        options.Servers.Add(patch);
        patch.Process = new();
        Assert.Throws<InvalidOperationException>(() => _options.BindPatch(options));
        patch.Process = null;
        foreach (var host in new[] { "patchsvr", "localhost.", "127.0.0.1", "::1" })
        {
            patch.Host = host;
            Assert.Throws<InvalidOperationException>(() => _options.BindPatch(options));
        }
        patch.Host = "patch.lab";
        _options.BindPatch(options);
        Assert.Equal(1281u, options.ObservationOnlyServiceId);
        options.Servers.Add(patch);
        Assert.Throws<InvalidOperationException>(() => _options.BindPatch(options));
    }

    [Fact]
    public async Task BindingApprovalAndRevocationAreDurableAndAudited()
    {
        await using var db = new ControlDb(new DbContextOptionsBuilder<ControlDb>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await Upgrade.Initialize(db);
        await db.Database.ExecuteSqlRawAsync("DROP TABLE AgentBindings");
        await Upgrade.Initialize(db);
        await Upgrade.Initialize(db);
        var registry = new AgentSessions(_options, _time);
        await registry.Register(db, new string('a', 64));
        db.ChangeTracker.Clear();
        var binding = await db.AgentBindings.SingleAsync();
        Assert.Equal(new string('A', 64), binding.Fingerprint);
        await registry.Register(db, null);
        db.ChangeTracker.Clear();
        Assert.Null((await db.AgentBindings.SingleAsync()).Fingerprint);
        Assert.Equal(2, await db.Audit.CountAsync(x => x.Action == "Agent.Binding"));
    }

    [Fact]
    public async Task RotationUpgradesExistingBindingAndRejectsStalePinsOrPendingChecks()
    {
        await using var db = new ControlDb(new DbContextOptionsBuilder<ControlDb>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await Upgrade.Initialize(db);
        var registry = new AgentSessions(_options, _time);
        var pin = new string('A', 64);
        var next = new string('B', 64);
        await registry.Register(db, pin);
        db.ChangeTracker.Clear();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE AgentBindings DROP COLUMN PinnedJournalId");
        await Upgrade.Initialize(db);
        await Upgrade.Initialize(db);
        await registry.Register(db, pin.ToLowerInvariant());
        await Assert.ThrowsAsync<InvalidOperationException>(() => registry.Register(db, next));
        await Assert.ThrowsAsync<ArgumentException>(() => registry.Rotate(db, pin, "invalid"));
        await Assert.ThrowsAsync<ArgumentException>(() => registry.Rotate(db, pin, pin.ToLowerInvariant()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => registry.Rotate(db, next, pin));
        await registry.Rotate(db, pin, next.ToLowerInvariant());
        db.ChangeTracker.Clear();
        var binding = await db.AgentBindings.SingleAsync();
        Assert.Equal(2, binding.Revision);
        Assert.Equal(next, binding.Fingerprint);
        Assert.Single(await db.Audit.Where(a => a.Action == "Agent.Binding" && a.Outcome == "Rotated").ToListAsync());
        var probes = new AgentProbes(_options, registry, _time);
        await probes.Lookup(db, Guid.NewGuid(), true, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => registry.Rotate(db, next, pin));
        await registry.Register(db, null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => registry.Rotate(db, next, pin));
        Assert.Null((await db.AgentBindings.AsNoTracking().SingleAsync()).Fingerprint);
    }

    [Fact]
    public async Task OfflineProbeExpiresWithoutDispatchAndCannotBeRequeued()
    {
        await using var db = new ControlDb(new DbContextOptionsBuilder<ControlDb>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await Upgrade.Initialize(db);
        var registry = new AgentSessions(_options, _time);
        var host = new AgentProbes(_options, registry, _time);
        var id = Guid.NewGuid();
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Lookup(db, id, true, default));
        await registry.Register(db, new string('A', 64));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Lookup(db, id, false, default));
        var probe = await host.Lookup(db, id, true, default);
        _time.Millis = 30000;
        await host.ProcessNext(db, Guid.NewGuid(), (_, _, _, _) => throw new InvalidOperationException(), default);
        Assert.Equal(ProbeStatus.Expired, probe.Status);
        Assert.Equal(probe.StepId, (await host.Lookup(db, id, true, default)).StepId);
        Assert.Equal(1, await db.AgentProbes.CountAsync());
        Assert.False(await db.Audit.AnyAsync(a => a.Outcome == "Issued"));
    }

    private static X509Certificate2 Leaf(X509Certificate2 root, bool client)
    {
        using var key = ECDsa.Create();
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid(client ? "1.3.6.1.5.5.7.3.2" : "1.3.6.1.5.5.7.3.1") }, true));
        using var leaf = request.Create(root, DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddHours(1), RandomNumberGenerator.GetBytes(16));
        return leaf.CopyWithPrivateKey(key);
    }

    [Fact]
    public async Task RealAgentPortAcceptsOnlyApprovedClientAndDropsRevokedConnection()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        using var key = ECDsa.Create();
        var request = new CertificateRequest("CN=Agent test CA", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var ca = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        using var server = Leaf(ca, false);
        using var client = Leaf(ca, true);
        using var other = Leaf(ca, true);
        var sessions = new AgentSessions(_options, TimeProvider.System);
        var epoch = Guid.NewGuid();
        sessions.Update(Binding(client.GetCertHashString(HashAlgorithmName.SHA256)), true);
        await using var app = AgentListener.Build(new(sessions, epoch), IPAddress.Loopback, 0, server, ca);
        await app.StartAsync(ct);
        try
        {
            var uri = new Uri(app.Urls.Single() + AgentProtocol.Path);
            await using var invalid = AgentWorker.Connect(uri, other, ca);
            await Assert.ThrowsAnyAsync<Exception>(() => invalid.StartAsync(ct));
            ct.ThrowIfCancellationRequested();
            await using var hub = AgentWorker.Connect(uri, client, ca);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            hub.Closed += _ => { closed.TrySetResult(); return Task.CompletedTask; };
            await hub.StartAsync(ct);
            var session = await hub.InvokeAsync<AgentSession>("Open", Hello, ct);
            Assert.Equal(epoch, session.ServerEpoch);
            await hub.InvokeAsync("Report", Frame(session, 1), ct);
            Assert.Null(sessions.CurrentProbeTarget());
            Assert.Equal(AgentProcess.Running, sessions.Read().Process);
            await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync("ExecuteServiceAction", ct));
            sessions.Update(null, true);
            await closed.Task.WaitAsync(ct);
            Assert.Equal(AgentLink.Revoked, sessions.Read().Link);
        }
        finally { await app.StopAsync(); }
    }

    private sealed class DockerApi : HttpMessageHandler
    {
        public volatile bool Available = true;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/v1.45/containers/4open-patchsvr/json", request.RequestUri!.PathAndQuery);
            return Task.FromResult(Available ? DockerControlTests.Container("running", service: "patchsvr", name: "patchsvr")
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }

    [Fact]
    public async Task WorkerReadsOnlyPatchOverUnixSocketAndReconnectsAfterReapproval()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var ct = limit.Token;
        var folder = Directory.CreateTempSubdirectory("agent-");
        try
        {
            var socket = Path.Combine(folder.FullName, "observer.sock");
            var builder = WebApplication.CreateSlimBuilder([]);
            builder.WebHost.ConfigureKestrel(k => k.ListenUnixSocket(socket));
            await using var observer = builder.Build();
            var docker = new DockerApi();
            using var api = new HttpClient(docker) { BaseAddress = new("http://localhost/") };
            DockerHelper::DockerRoutes.Map(observer, new(api, "4open"), true);
            await observer.StartAsync(ct);
            using var local = DockerHelper::FourOpen.Containers.ContainerWire.Connect(socket);
            using var post = await local.PostAsync($"patchsvr/restart/{Guid.NewGuid()}", null, ct);
            Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
            using var otherService = await local.GetAsync("worldsvr", ct);
            Assert.Equal(HttpStatusCode.NotFound, otherService.StatusCode);

            using var key = ECDsa.Create();
            var request = new CertificateRequest("CN=Agent test CA", key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            using var ca = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
            using var server = Leaf(ca, false);
            using var client = Leaf(ca, true);
            var pin = client.GetCertHashString(HashAlgorithmName.SHA256);
            var sessions = new AgentSessions(_options, TimeProvider.System);
            sessions.Update(Binding(pin), true);
            var epoch = Guid.NewGuid();
            await using var host = AgentListener.Build(new(sessions, epoch), IPAddress.Loopback, 0, server, ca);
            await host.StartAsync(ct);
            var pfx = Path.Combine(folder.FullName, "client.pfx");
            var root = Path.Combine(folder.FullName, "root.cer");
            await File.WriteAllBytesAsync(pfx, client.Export(X509ContentType.Pfx), ct);
            await File.WriteAllBytesAsync(root, ca.Export(X509ContentType.Cert), ct);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agent:JournalDirectory"] = Path.Combine(folder.FullName, "journal"),
                ["Agent:NodeId"] = _options.NodeId.ToString(),
                ["Agent:EnvironmentId"] = _options.EnvironmentId,
                ["Agent:Endpoint"] = host.Urls.Single() + AgentProtocol.Path,
                ["Agent:CertificateFile"] = pfx,
                ["Agent:ServerCa"] = root
            }).Build();
            using var monitor = new PatchMonitor(socket);
            using var worker = new AgentWorker(config, monitor, NullLogger<AgentWorker>.Instance);
            async Task WaitFor(AgentProcess state)
            {
                while (sessions.Read() is not { Link: AgentLink.Live } reading || reading.Process != state)
                    await Task.Delay(50, ct);
            }
            await worker.StartAsync(ct);
            try
            {
                await WaitFor(AgentProcess.Running);
                var hub = host.Services.GetRequiredService<IHubContext<AgentHub>>();
                var target = Assert.IsType<AgentSessions.ProbeTarget>(sessions.CurrentProbeTarget());
                var step = new PatchStep(Guid.NewGuid(), Guid.NewGuid(), "lab", _options.NodeId, target.Revision,
                    target.JournalId, AgentProtocol.Patch, DateTimeOffset.UtcNow.AddSeconds(30).ToUnixTimeMilliseconds());
                var query = new StepRequest(epoch, target.SessionId, step);
                var connection = hub.Clients.Client(target.Connection);
                var observed = await connection.InvokeAsync<StepReply>("ObservePatch", query, ct);
                Assert.Equal(StepOutcome.Observed, observed.Outcome);
                Assert.Equal(ObservedState.Running, observed.State);
                docker.Available = false;
                Assert.Equal(observed, await connection.InvokeAsync<StepReply>("ReadStep", query, ct));
                await WaitFor(AgentProcess.Unknown);
                sessions.Update(null, true);
                Assert.Equal(AgentLink.Revoked, sessions.Read().Link);
                docker.Available = true;
                using var replacement = Leaf(ca, true);
                var newPin = replacement.GetCertHashString(HashAlgorithmName.SHA256);
                await File.WriteAllBytesAsync(pfx + ".next", replacement.Export(X509ContentType.Pfx), ct);
                File.Move(pfx + ".next", pfx, true);
                var restored = Binding(newPin);
                restored.Revision++;
                sessions.Update(restored, true);
                await WaitFor(AgentProcess.Running);
                var rotated = Assert.IsType<AgentSessions.ProbeTarget>(sessions.CurrentProbeTarget());
                Assert.NotEqual(target.SessionId, rotated.SessionId);
                Assert.Equal(target.JournalId, rotated.JournalId);
                Assert.False(sessions.Approved(pin));
            }
            finally
            {
                await worker.StopAsync(CancellationToken.None);
                await host.StopAsync();
                await observer.StopAsync();
            }
        }
        finally { folder.Delete(true); }
    }
}
