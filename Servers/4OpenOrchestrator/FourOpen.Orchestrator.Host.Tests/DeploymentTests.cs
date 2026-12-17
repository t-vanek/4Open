extern alias DockerHelper;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using FourOpen.Admin.Client;
using FourOpen.Agent.Worker;
using FourOpen.Communication;
using FourOpen.Orchestrator.Host.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.AspNetCore.SignalR;
using OtpNet;
using Engine = DockerHelper::DeploymentEngine;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed partial class AgentTests
{
    private const string Pause = "registry.k8s.io/pause@sha256:ee6521f290b2168b6e0935a181d4cff9be1ac3f505666ef0e3c98fae8199917a";
    private static Catalog Pilot(string instance = "eu") => new("lab", instance, "db", new()
        { ["pilot"] = new() { ["patch"] = new(Pause, "Patch", ["alpha"]) } });
    private static string Document(string instance = "eu") => $$"""
        apiVersion: 4open.io/v1
        kind: GameInstance
        metadata: {name: {{instance}}, environment: lab, baseRevision: 0}
        spec:
          packageSet: pilot
          database: {connectionRef: db}
          services:
            - {name: patch, node: alpha, type: Patch, state: Running}
        """;

    [Fact]
    public void StrictYamlRejectsUnsafeInput()
    {
        foreach (var bad in new[] { "type: World", "type: Patch, command: id", "type: Patch, node: alpha",
            "type: Patch, serverId: 0", "type: &alias Patch", "type: Patch, resources: {memory: 1GiB2}" })
            Assert.ThrowsAny<Exception>(() => Manifest.Read(Document().Replace("type: Patch", bad)).Resolve(Pilot()));
        var annotated = "# Změny 🐧\r\n" + Document().Replace("baseRevision: 0}", "baseRevision: 0} # původní");
        Assert.Equal(annotated.Replace("baseRevision: 0", "baseRevision: 27"), Manifest.Editable(annotated, 27));
        var exported = Manifest.Read(Document()).Export(7);
        Assert.Equal(7, Manifest.Read(exported).Metadata.BaseRevision);
        Assert.Single(Manifest.Read(exported).Resolve(Pilot()));
    }

    [Fact]
    public async Task ReconnectOnlyLooksUpIssuedStepEvenAfterBothProcessesRestart()
    {
        var dir = Directory.CreateTempSubdirectory("journal-");
        try
        {
            var node = Guid.NewGuid();
            var actor = new Operator(Guid.NewGuid(), 1, Guid.NewGuid());
            var journal = new PatchJournal(dir.FullName, "lab", node, TimeProvider.System);
            var pin = new string('A', 64);
            Fleet New() => new(dir.FullName, Pilot(), new() { ["alpha"] = pin }, TimeProvider.System);
            var hello = new Handshake(2, "alpha", "lab", "eu", Guid.NewGuid(), journal.Id);
            Task<bool> Allow(Operator op, bool _) => Task.FromResult(op == actor);
            int executions = 0;
            Task<StepResult> Perform(ActionStep step)
            {
                executions++;
                return Task.FromResult(new StepResult(step.OperationId, step.StepId, "Succeeded",
                    new("patch", "container", "first", step.Digest, true, true, Image: Pause)));
            }
            StepResult receipt;
            using (var fleet = New())
            {
                Assert.Throws<HubException>(() => fleet.Open(hello, "one", new string('B', 64)));
                var session = fleet.Open(hello, "one", pin);
                var frame = new Inventory("alpha", hello.Boot, session.Id, 1, journal.Id, []);
                Assert.Null(await fleet.Report("one", frame, Allow));
                await Assert.ThrowsAsync<HubException>(() => fleet.Report("one", frame, Allow));
                var plan = fleet.Plan(actor, Document());
                Assert.Equal("Create", Assert.Single(plan.Changes).Action);
                Assert.Throws<InvalidDataException>(() => fleet.Apply(actor, "bad", false));
                var op = fleet.Apply(actor, plan.Hash, false);
                Assert.Equal(op, fleet.Apply(actor, plan.Hash, false));
                var work = await fleet.Report("one", frame with { Sequence = 2 }, Allow);
                Assert.False(work!.LookupOnly);
                receipt = await journal.Execute(work, Perform);
            }
            using (var fleet = New())
            {
                var other = hello with { Boot = Guid.NewGuid() };
                Assert.Throws<HubException>(() => fleet.Open(other with { Journal = Guid.NewGuid() }, "wrong", pin));
                var session = fleet.Open(other, "two", pin);
                var frame = new Inventory("alpha", other.Boot, session.Id, 1, journal.Id, [receipt.Observed!]);
                var query = await fleet.Report("two", frame, Allow);
                Assert.True(query!.LookupOnly);
                var reopened = new PatchJournal(dir.FullName, "lab", node, TimeProvider.System, false);
                var result = await reopened.Execute(query, Perform);
                Assert.Equal(receipt, result);
                Assert.Equal(result, await reopened.Execute(query with { LookupOnly = false }, Perform));
                Assert.Equal(1, executions);
                Assert.Throws<HubException>(() => fleet.Complete("one", receipt));
                fleet.Complete("two", result);
                await fleet.Report("two", frame with { Sequence = 2 }, Allow);
                Assert.Throws<InvalidDataException>(() => fleet.Plan(actor, Document()));
                Assert.Empty(fleet.Plan(actor, fleet.Export(1)).Changes);
                var restart = fleet.Plan(actor, fleet.Export(1), "patch");
                await fleet.Report("two", frame with { Sequence = 3, Services = [receipt.Observed! with { Generation = "second" }] }, Allow);
                Assert.Throws<InvalidDataException>(() => fleet.Apply(actor, restart.Hash, false));
            }
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task DeploymentOverTlsAndOperatorMfa()
    {
        var live = Environment.GetEnvironmentVariable("FOUROPEN_DOCKER_TEST") == "1";
        if (!OperatingSystem.IsLinux()) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        var ct = limit.Token;
        var folder = Directory.CreateTempSubdirectory("infra-");
        string At(string name) => Path.Combine(folder.FullName, name);
        var instance = "lab" + Guid.NewGuid().ToString("N");
        var catalog = Pilot(instance);
        // The second image exits immediately. A real failure must bring the original ID back.
        const string exits = "mcr.microsoft.com/dotnet/aspnet@sha256:58897b6b156e7c62003bc29d3c7f6d1f203e29d018fa30dbe7f2bc9d4bf3e065";
        catalog.Sets["pilot"]["patch"] = catalog.Sets["pilot"]["patch"] with { DataSchema = "schema-one" };
        catalog.Sets["broken"] = new() { ["patch"] = new(exits, "Patch", ["alpha"], DataSchema: "schema-one", RollbackTo: ["upgrade"]) };
        catalog.Sets["upgrade"] = catalog.Sets["pilot"];
        using var docker = DockerHelper::FourOpen.Containers.ContainerWire.Connect("/var/run/docker.sock");
        if (live)
        {
            using var probe = DockerHelper::FourOpen.Containers.ContainerWire.Connect("/var/run/docker.sock");
            docker.BaseAddress = await DockerHelper::DockerEvents.Negotiate(probe);
        }
        var engine = new Engine(docker, catalog, "alpha", folder.FullName);
        try
        {
            using var key = ECDsa.Create();
            var request = new CertificateRequest("CN=Test CA", key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            using var ca = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
            using var server = Leaf(ca, false);
            using var agent = Leaf(ca, true);
            File.WriteAllBytes(At("ca.cer"), ca.Export(X509ContentType.Cert));
            File.WriteAllBytes(At("server.pfx"), server.Export(X509ContentType.Pfx));
            File.WriteAllBytes(At("agent.pfx"), agent.Export(X509ContentType.Pfx));
            var json = JsonSerializer.SerializeToUtf8Bytes(catalog);
            File.WriteAllBytes(At("catalog.json"), json);
            File.WriteAllText(At("publisher.pem"), key.ExportSubjectPublicKeyInfoPem());
            File.WriteAllBytes(At("catalog.sig"), key.SignData(json, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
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
            config["ConnectionStrings:LocalState"] = $"Data Source={At("state.db")};Pooling=False";
            config["Identity:KeyDirectory"] = At("keys");
            config["Identity:RequireMfa"] = "true";
            config["Infrastructure:Enabled"] = "true";
            config["Infrastructure:ServerPfx"] = At("server.pfx");
            config["Infrastructure:ClientCa"] = At("ca.cer");
            config["Infrastructure:Nodes:alpha"] = agent.GetCertHashString(HashAlgorithmName.SHA256);
            config["Infrastructure:Port"] = port.ToString();
            config["Infrastructure:Address"] = "127.0.0.1";
            config["Infrastructure:Directory"] = folder.FullName;
            config["Infrastructure:Catalog"] = folder.FullName;
            config["Permissions:1"] = "services.read,agents.read,agents.control,services.start,services.stop,audit.read";
            config["Agent:Endpoint"] = $"https://127.0.0.1:{port}/agents/v2";
            config["Agent:NodeId"] = Guid.NewGuid().ToString();
            config["Agent:EnvironmentId"] = "lab";
            config["Agent:Instance"] = instance;
            config["Agent:Node"] = "alpha";
            config["Agent:JournalDirectory"] = At("journal");
            config["Agent:ServerCa"] = At("ca.cer");
            config["Agent:CertificateFile"] = At("agent.pfx");
            await using var app = ControlHost.Build(builder);
            await ControlHost.Prepare(app.Services, true);
            const string password = "Test operator password-2026!";
            var accounts = app.Services.GetRequiredService<Accounts>();
            await accounts.Provision("alice", 1, password, ct);
            var secret = (await accounts.Enroll("alice", ct)).Split("secret=")[1].Split('&')[0];
            await ControlHost.Prepare(app.Services, false);
            await app.StartAsync(ct);
            var b = WebApplication.CreateSlimBuilder([]);
            b.Logging.SetMinimumLevel(LogLevel.Warning);
            b.WebHost.ConfigureKestrel(k => k.ListenUnixSocket(At("api.sock")));
            await using var helper = b.Build();
            Reading[] readings = [];
            if (live)
            {
                helper.MapGet("/inventory", (CancellationToken token) => engine.Inventory(token));
                helper.MapPost("/execute", (ActionStep step, CancellationToken token) => engine.Execute(step, token));
            }
            else
            {
                helper.MapGet("/inventory", () => readings);
                helper.MapPost("/execute", (ActionStep step) =>
                {
                    if (step.Action == "Prepare")
                        return new StepResult(step.OperationId, step.StepId, "Succeeded", readings.SingleOrDefault(), step.Digest);
                    var id = step.Action == "Replace" ? "replacement" : "id";
                    if (step.Action == "Replace" && step.Target.PackageSet == "broken")
                    {
                        readings = [readings.Single() with { Generation = Guid.NewGuid().ToString() }];
                        return new StepResult(step.OperationId, step.StepId, "RolledBack", readings.Single(), Reason: "CandidateNotReady");
                    }
                    readings = step.Action == "Remove" ? [] : [new Reading("patch", id, Guid.NewGuid().ToString(),
                        step.Digest, step.Target.State == "Running", true, Image: Pause)];
                    return new StepResult(step.OperationId, step.StepId, "Succeeded", readings.SingleOrDefault());
                });
            }
            await helper.StartAsync(ct);
            using var worker = new DeploymentWorker(config, NullLogger<DeploymentWorker>.Instance)
                { ObserverPath = At("api.sock"), ControllerPath = At("api.sock") };
            await worker.StartAsync(ct);
            try
            {
                var uri = new Uri(app.Urls.Single());
                using var http = new HttpClient(new HttpClientHandler
                {
                    AllowAutoRedirect = false,
                    ServerCertificateCustomValidationCallback = (_, peer, _, _) => server.Equals(peer)
                }) { BaseAddress = new Uri(uri, "/infrastructure/v1/") };
                Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("status", ct)).StatusCode);
                Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync($"operations/{Guid.NewGuid()}", ct)).StatusCode);
                var otp = new Totp(Base32Encoding.ToBytes(secret)).ComputeTotp();
                var grant = await NativeLogin.AuthorizeAsync(http, uri, "alice", password, otp, ct);
                http.DefaultRequestHeaders.Authorization = new("Bearer", grant.Access);
                async Task<JsonNode> Wait(string? status)
                {
                    while (true)
                    {
                        var state = (await http.GetFromJsonAsync<JsonNode>("status", ct))!;
                        Assert.DoesNotContain((string?)state["status"], new[] { "Failed", "Unknown", "Stale", "Denied" });
                        if ((bool)state["nodes"]![0]!["online"]! && (string?)state["status"] == status) return state;
                        await Task.Delay(100, ct);
                    }
                }
                async Task<JsonNode> Apply(string yaml, string action, string? restart = null, string expected = "Succeeded")
                {
                    using var plan = await http.PostAsJsonAsync("preview", new { yaml, restart }, ct);
                    var body = await plan.Content.ReadAsStringAsync(ct);
                    Assert.True(plan.IsSuccessStatusCode, body);
                    var proposal = JsonNode.Parse(body)!;
                    Assert.Equal(action, (string?)proposal["changes"]![0]!["action"]);
                    using var response = await http.PostAsync("confirm/" + (string?)proposal["hash"], null, ct);
                    response.EnsureSuccessStatusCode();
                    return await Wait(expected);
                }
                var draft = await http.GetStringAsync("draft", ct);
                Assert.Empty(Manifest.Read(draft).Resolve(catalog));
                Assert.Empty((await Wait(null))["nodes"]![0]!["services"]!.AsArray());
                await Apply(Document(instance), "Create");
                await Apply(await http.GetStringAsync("export", ct), "Restart", "patch");
                await Apply((await http.GetStringAsync("export", ct)).Replace("Running", "Stopped"), "Stop");
                await Apply(await http.GetStringAsync("export?revision=1", ct), "Start");
                var good = await Apply((await http.GetStringAsync("export", ct)).Replace("packageSet: pilot", "packageSet: upgrade"), "Replace");
                Assert.Equal(2, (int)good["stepCount"]!);
                var original = good["nodes"]![0]!["services"]![0]!;
                var rolledBack = await Apply((await http.GetStringAsync("draft", ct)).Replace("packageSet: upgrade", "packageSet: broken"),
                    "Replace", expected: "RolledBack");
                var restored = rolledBack["nodes"]![0]!["services"]![0]!;
                Assert.Equal((string?)original["id"], (string?)restored["id"]);
                Assert.NotEqual((string?)original["generation"], (string?)restored["generation"]);
                Assert.True((bool)restored["running"]!);
                Assert.Equal("CandidateNotReady", (string?)rolledBack["last"]!["reason"]);
                Assert.Equal("Drift", (string?)rolledBack["verification"]![0]!["container"]);
                // Re-approving the working revision records the desired state without another restart.
                using var reconcile = await http.PostAsJsonAsync("preview", new { yaml = await http.GetStringAsync("draft?revision=5", ct) }, ct);
                var proposal = await reconcile.Content.ReadFromJsonAsync<JsonNode>(ct);
                Assert.Empty(proposal!["changes"]!.AsArray());
                using var accept = await http.PostAsync("confirm/" + (string?)proposal["hash"], null, ct);
                accept.EnsureSuccessStatusCode();
                var past = await http.GetFromJsonAsync<JsonNode>("operations/" + rolledBack["operationId"], ct);
                Assert.Equal("RolledBack", (string?)past!["status"]);
                Assert.Equal("Replace", (string?)past["currentStep"]!["action"]);
                Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"operations/{Guid.NewGuid()}", ct)).StatusCode);
                var removed = await Apply(Document(instance).Split("  services:")[0].Replace("baseRevision: 0", "baseRevision: 7"), "Remove");
                Assert.Empty(removed["nodes"]![0]!["services"]!.AsArray());
            }
            finally
            {
                await worker.StopAsync(default);
                await helper.StopAsync();
                await app.StopAsync();
            }
        }
        finally
        {
            if (live)
                foreach (var item in await engine.Inventory(default))
                    if (item.Managed) await docker.DeleteAsync($"containers/{item.Id}?force=true&v=false");
            folder.Delete(true);
        }
    }
}
