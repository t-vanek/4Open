extern alias DockerHelper;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FourOpen.Admin.Client;
using FourOpen.Agent.Worker;
using FourOpen.Orchestrator.Contracts.V2;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed partial class AgentTests
{
    [Fact]
    public void AmbiguousFleetConfigurationIsRejected()
    {
        var first = new AgentNodeOptions(Guid.NewGuid(), "P01", 1);
        var second = new AgentNodeOptions(Guid.NewGuid(), "P02", 2);
        var options = new AgentOptions
        {
            EnvironmentId = "lab", Nodes = [first, second],
            ClientCa = Path.GetFullPath("ca.cer"), ServerPfx = Path.GetFullPath("host.pfx")
        };
        options.Validate();
        foreach (var duplicate in new[] { second with { NodeId = first.NodeId }, second with { NodeName = "p01" },
                     second with { PatchServerId = 1 }, second with { PatchServerId = 0 } })
        {
            options.Nodes = [first, duplicate];
            Assert.Throws<InvalidOperationException>(options.Validate);
        }
    }

    [Fact]
    public Task TwoAuthenticatedWindowsShareAnOperatorButNeverANode() => ExerciseFleet(false);

    [Fact]
    public Task RemoteControlIsScopedAndVerifiedOverMutualTls() => ExerciseFleet(true);

    [Fact]
    public Task MaintenanceDefersRecoveryUntilWorldAndRechecksPermissionsOverMutualTls() => ExerciseFleet(true, true);

    private async Task ExerciseFleet(bool control, bool automation = false)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var ct = limit.Token;
        var folder = Directory.CreateTempSubdirectory("agent-fleet-");
        string FileAt(string path) => Path.Combine(folder.FullName, path);
        try
        {
            using var key = ECDsa.Create();
            var request = new CertificateRequest("CN=Fleet test CA", key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            using var ca = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
            using var server = Leaf(ca, false);
            using var first = Leaf(ca, true);
            using var second = Leaf(ca, true);
            File.WriteAllBytes(FileAt("ca.cer"), ca.Export(X509ContentType.Cert));
            File.WriteAllBytes(FileAt("server.pfx"), server.Export(X509ContentType.Pfx));
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = "Development", ContentRootPath = folder.FullName,
                ApplicationName = typeof(ControlHost).Assembly.GetName().Name
            });
            builder.Logging.SetMinimumLevel(LogLevel.Warning);
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(server)));
            var config = builder.Configuration;
            config["ConnectionStrings:LocalState"] = $"Data Source={FileAt("state.db")};Pooling=False";
            config["Identity:KeyDirectory"] = FileAt("keys");
            config["Control:ProcessStateDirectory"] = FileAt("processes");
            config["Control:ConfiguredServersOnly"] = "true";
            config["Agents:Enabled"] = "true";
            config["Agents:ServerPfx"] = FileAt("server.pfx");
            config["Agents:ClientCa"] = FileAt("ca.cer");
            config["Agents:EnvironmentId"] = "lab";
            config["Agents:Port"] = port.ToString();
            if (control)
            {
                config["Agents:Nodes:1:EnableControl"] = "true";
                config["Agents:Nodes:1:EnableAutomation"] = automation.ToString();
                config["Permissions:1"] = "services.read,agents.read,agents.control,services.start,services.stop,operations.read.own" +
                    (automation ? ",agents.automation" : "");
            }
            var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
            for (int i = 0; i < ids.Length; i++)
            {
                config[$"Agents:Nodes:{i}:NodeId"] = ids[i].ToString();
                config[$"Agents:Nodes:{i}:NodeName"] = $"P0{i+1}";
                config[$"Agents:Nodes:{i}:PatchServerId"] = (i+1).ToString();
                var kinds = new[] { "Patch", "World", "Map", "Login", "TLog", "Map" };
                for (int j = 0; j < kinds.Length; j++)
                {
                    var prefix = $"Agents:Nodes:{i}:Services:{j}";
                    config[$"{prefix}:Kind"] = kinds[j];
                    config[$"{prefix}:Group"] = j is 0 or 3 or 4 ? "0" : "1";
                    config[$"{prefix}:ServerId"] = j == 5 ? "2" : "1";
                }
                config[$"Control:Servers:{i}:Host"] = Environment.MachineName;
                config[$"Control:Servers:{i}:Port"] = (3717+i).ToString();
                config[$"Control:Servers:{i}:Type"] = "5";
                config[$"Control:Servers:{i}:Group"] = "0";
                config[$"Control:Servers:{i}:ServerId"] = (i+1).ToString();
                config[$"Control:Servers:{i}:MonitorChannel"] = "true";
                config[$"Control:Servers:{i}:PeerTls:ServerName"] = "localhost";
            }
            await using var app = ControlHost.Build(builder);
            await ControlHost.Prepare(app.Services, true);
            const string password = "Test operator password-2026!";
            var op = await app.Services.GetRequiredService<Accounts>().Provision("alice", 1, password, ct);
            await ControlHost.Prepare(app.Services, false);
            var fleet = app.Services.GetRequiredService<AgentFleet>();
            await using var db = await app.Services.GetRequiredService<IDbContextFactory<ControlDb>>().CreateDbContextAsync(ct);
            await fleet.Nodes[0].Sessions.Register(db, first.GetCertHashString(HashAlgorithmName.SHA256));
            await fleet.Nodes[1].Sessions.Register(db, second.GetCertHashString(HashAlgorithmName.SHA256));
            await app.StartAsync(ct);
            var observerBuilder = WebApplication.CreateSlimBuilder([]);
            observerBuilder.Logging.SetMinimumLevel(LogLevel.Warning);
            observerBuilder.WebHost.ConfigureKestrel(k => k.ListenUnixSocket(FileAt("monitor.sock")));
            await using var observer = observerBuilder.Build();
            var engine = new ActionDocker { WorldStopped = automation };
            using var docker = new HttpClient(control ? engine : new ServiceObservationTests.FakeDocker()) { BaseAddress = new("http://localhost/") };
            DockerHelper::DockerRoutes.Map(observer, new(docker, "4open"), true, true);
            await observer.StartAsync(ct);
            var controllerBuilder = WebApplication.CreateSlimBuilder([]);
            controllerBuilder.Logging.SetMinimumLevel(LogLevel.Warning);
            controllerBuilder.WebHost.ConfigureKestrel(k => k.ListenUnixSocket(FileAt("control.sock")));
            await using var controller = controllerBuilder.Build();
            DockerHelper::DockerRoutes.Map(controller, new(docker, "4open"), false, agentControl: true);
            if (control) await controller.StartAsync(ct);
            using var monitor = new PatchMonitor(FileAt("absent.sock"));
            using var monitored = new PatchMonitor(FileAt("monitor.sock"));
            AgentWorker Worker(int i, X509Certificate2 certificate)
            {
                File.WriteAllBytes(FileAt($"{i}.pfx"), certificate.Export(X509ContentType.Pfx));
                var settings = new ConfigurationManager();
                settings["Agent:Endpoint"] = $"https://127.0.0.1:{port}/agents/v1";
                settings["Agent:ServerCa"] = FileAt("ca.cer");
                settings["Agent:CertificateFile"] = FileAt($"{i}.pfx");
                settings["Agent:NodeId"] = ids[i].ToString();
                settings["Agent:EnvironmentId"] = "lab";
                settings["Agent:JournalDirectory"] = FileAt($"journal{i}");
                settings["Agent:EnableControl"] = control.ToString();
                return new(settings, i == 0 ? monitor : monitored, NullLogger<AgentWorker>.Instance)
                    { ControlSocket = FileAt("control.sock") };
            }
            using var one = Worker(0, first);
            using var two = Worker(1, second);
            try
            {
                await one.StartAsync(ct);
                await two.StartAsync(ct);
                while (fleet.Nodes.Any(n => n.Current?.Latest.Agent?.Link != AgentLink.Live))
                    await Task.Delay(100, ct);
                var uri = new Uri(app.Urls.Single());
                using var http = new HttpClient(new HttpClientHandler
                {
                    AllowAutoRedirect = false,
                    ServerCertificateCustomValidationCallback = (_, peer, _, _) => server.Equals(peer)
                });
                var grant = await NativeLogin.AuthorizeAsync(http, uri, "alice", password, "", ct);
                Task<AdminSessionV2> Connect(int index, AgentTarget? initial = null) => AdminSessionV2.ConnectAsync(uri,
                    () => Task.FromResult<string?>(grant.Access), o =>
                    {
                        o.WebSocketConfiguration = ws => ws.RemoteCertificateValidationCallback =
                            (_, peer, _, _) => server.Equals(peer);
                    }, ct, index != 1, (nodes, _) =>
                    {
                        Assert.Equal(2, nodes.Count);
                        return Task.FromResult(nodes[index]);
                    }, initial);
                var configured = fleet.Nodes[0].Choice.Target;
                Assert.Equal("Forbidden", (await Assert.ThrowsAsync<ControlException>(() =>
                    Connect(-1, configured with { EnvironmentId = "other" }))).Code);
                await using var a = await Connect(-1, configured);
                await using var b = await Connect(1);
                Assert.Equal("AlreadyLoggedIn", (await Assert.ThrowsAsync<ControlException>(() => Connect(0))).Code);
                Assert.Equal("Forbidden", (await Assert.ThrowsAsync<ControlException>(() => a.GetAuditAsync(5, ct))).Code);
                if (control)
                {
                    if (automation) await CheckAutomation(b, engine, config, db, op, ct);
                    else await CheckRemoteControl(a, b, engine, config, db, op, ct);
                    return;
                }
                Assert.Equal("TargetChanged", (await Assert.ThrowsAsync<ControlException>(() => a.RequestAgentProbeAsync(
                    new(Guid.NewGuid(), Guid.NewGuid(), ids[1], 1), ct))).Code);
                var operation = Guid.NewGuid();
                await a.RequestAgentProbeAsync(new(Guid.NewGuid(), operation, ids[0], 1), ct);
                var sample = b.State.Latest.SampleSequence;
                while (b.State.Latest.SampleSequence == sample || (await a.GetAgentDiagnosticsAsync(
                    new(Guid.NewGuid(), operation), ct)).Match?.Status != "Unavailable") await Task.Delay(200, ct);
                var unrelated = await b.GetAgentDiagnosticsAsync(new(Guid.NewGuid(), operation), ct);
                var left = (await a.GetAgentDiagnosticsAsync(new(Guid.NewGuid()), ct)).Instance!;
                var right = unrelated.Instance!;
                foreach (var session in new[] { a, b })
                {
                    IInstanceReader reader = session;
                    Assert.True(reader.SupportsInstance);
                    var snapshot = await reader.GetInstanceAsync(ct);
                    while (snapshot.Infrastructure == null ||
                        (OperatingSystem.IsLinux() || OperatingSystem.IsWindows()) && snapshot.Infrastructure.CpuPercent == null)
                    {
                        await Task.Delay(250, ct);
                        snapshot = await reader.GetInstanceAsync(ct);
                    }
                    Assert.Equal(session.SelectedAgent!.Target.NodeId, snapshot.Instance.InstanceId);
                    Assert.Equal(snapshot.Agent.NodeId, snapshot.Instance.InstanceId);
                    Assert.Equal("lab", snapshot.Instance.EnvironmentId);
                    Assert.Equal(6, snapshot.Instance.Services.Length);
                    var overview = await reader.GetInstanceOverviewAsync(ct);
                    Assert.Equal(snapshot.Instance.InstanceId, overview.Instance.InstanceId);
                    Assert.Equal(6, overview.Instance.Services.Length);
                    IInfrastructureReader infrastructure = session;
                    Assert.True(infrastructure.SupportsInfrastructure);
                    var metrics = await infrastructure.GetInfrastructureAsync(ct);
                    Assert.Equal(snapshot.Instance.InstanceId, metrics.Agent.NodeId);
                    Assert.Equal(snapshot.Instance.EnvironmentId, metrics.EnvironmentId);
                    Assert.Equal(snapshot.Infrastructure.Platform, metrics.Sample!.Platform);
                    Assert.NotNull(snapshot.Orchestrator);
                    Assert.NotNull(snapshot.AgentVersion);
                    var machine = snapshot.Infrastructure;
                    if (OperatingSystem.IsLinux() || OperatingSystem.IsWindows())
                    {
                        Assert.Equal(OperatingSystem.IsLinux() ? "Linux" : "Windows", machine.Platform);
                        Assert.True(machine.TotalMemoryBytes > 0);
                        Assert.InRange(machine.CpuPercent!.Value, 0, 100);
                    }
                    Assert.True(machine.VolumeBytes > 0);
                    Assert.True(machine.ExpiresAtUtc > snapshot.CapturedAtUtc);
                }
                Assert.Equal(ids[0], left.InstanceId);
                Assert.Equal(ids[1], right.InstanceId);
                Assert.Equal(6, left.Services.Length);
                Assert.Equal(6, right.Services.Length);
                Assert.All(left.Services, s => Assert.Equal(AgentProcess.Unknown, s.Measurement!.Observation!.Process));
                foreach (var service in right.Services)
                {
                    Assert.Equal(service.Id, service.Measurement!.Observation!.RegisteredId);
                    Assert.Equal(service.Kind switch
                    {
                        InstanceServiceKind.TLog => AgentProcess.Unknown,
                        InstanceServiceKind.Map when service.ServerId == 2 => AgentProcess.Stopped,
                        _ => AgentProcess.Running
                    }, service.Measurement.Observation.Process);
                }
                Assert.Empty(left.Services.Select(s => s.Id).Intersect(right.Services.Select(s => s.Id)));
                Assert.Equal(left.Services.Single(s => s.Kind == InstanceServiceKind.World).Id,
                    left.Services.First(s => s.Kind == InstanceServiceKind.Map).WorldId);
                foreach (var session in new[] { a, b })
                {
                    Assert.True(session.AllowsRealmGroup(1));
                    Assert.False(session.AllowsRealmGroup(2));
                    Assert.False(((IServiceManagement)session).AllowsServiceGroup(1));
                    Assert.False(session.SupportsServicePlans);
                    Assert.Equal(1, (await session.GetRealmAsync(1, ct)).Group);
                    Assert.Equal(6, session.State.Services.Length);
                    Assert.Equal(6, session.State.Latest.AgentServices!.Length);
                    Assert.All(session.State.Latest.AgentServices!, reading =>
                        Assert.Equal(session.SelectedAgent!.Target.NodeId, reading.NodeId));
                }
                config[$"ServiceGroups:Operators:{op:D}"] = "0";
                var filtered = (await b.GetAgentDiagnosticsAsync(new(Guid.NewGuid()), ct)).Instance!;
                Assert.Equal(3, filtered.Services.Length);
                Assert.All(filtered.Services, service => Assert.Equal(0, service.Group));
                Assert.Empty(unrelated.History);
                Assert.Null(unrelated.Match);
                Assert.False(unrelated.Pending);
                foreach (var session in new[] { a, b })
                {
                    var target = session.SelectedAgent!.Target;
                    while (session.State.Services.Length != 3 || session.State.Latest.AgentServices?.Length != 3)
                        await Task.Delay(100, ct);
                    var restrictedInstance = await session.GetInstanceAsync(ct);
                    Assert.Equal(3, restrictedInstance.Instance.Services.Length);
                    var limited = await session.GetInstanceOverviewAsync(ct);
                    Assert.Equal(3, limited.Instance.Services.Length);
                    Assert.All(limited.Instance.Services, service => Assert.Equal(0, service.Group));
                    Assert.All(restrictedInstance.Instance.Services, service => Assert.Equal(0, service.Group));
                    Assert.False(session.AllowsRealmGroup(1));
                    Assert.Equal("Forbidden", (await Assert.ThrowsAsync<ControlException>(() =>
                        session.GetRealmAsync(1, ct))).Code);
                    Assert.All(session.State.Services, service => Assert.Equal(0, service.GroupId));
                    Assert.All(session.State.Latest.AgentServices!, report => Assert.True(report.ServiceId < 65536));
                    Assert.Equal(target.ServiceId, session.State.Services.Single(s => s.TypeId == 5).Id);
                    Assert.Equal(target.NodeId, session.State.Latest.Agent!.NodeId);
                    Assert.Empty(session.State.Latest.Machines);
                    Assert.DoesNotContain(AccessPolicy.Start, session.Permissions);
                }
                Assert.Equal(ids[0], a.SelectedAgent!.Target.NodeId);
                Assert.Equal(ids[1], b.SelectedAgent!.Target.NodeId);
                Assert.True(await db.Audit.AnyAsync(x => x.OperatorId == op && x.OperationId == operation &&
                    x.Action.StartsWith("RequestAgentProbe/") && x.Action.EndsWith(ids[0].ToString("N")), ct));
                config[$"AgentAccess:Operators:{op:D}"] = ids[1].ToString();
                await a.Completion.WaitAsync(ct);
                Assert.Equal("Forbidden", (await Assert.ThrowsAsync<ControlException>(() => Connect(-1, configured))).Code);
                Assert.Equal(ids[1], (await b.GetAgentDiagnosticsAsync(new(Guid.NewGuid()), ct)).Node.NodeId);
                await b.DisposeAsync();
                // Only one node remains permitted. The selection callback must not run.
                await using var restricted = await Connect(-1);
                Assert.Equal(ids[1], restricted.SelectedAgent!.Target.NodeId);
                Assert.Equal(3, restricted.State.Services.Length);
                Assert.All(restricted.State.Services, service => Assert.Equal(0, service.GroupId));
            }
            finally
            {
                await one.StopAsync(default);
                await two.StopAsync(default);
                if (control) await controller.StopAsync(default);
                await observer.StopAsync(default);
                await app.StopAsync();
            }
        }
        finally { folder.Delete(true); }
    }
}
