using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using FourOpen.Admin.Client;
using FourOpen.Communication;
using FourOpen.Communication.GameHost;
using FourOpen.Orchestrator.Host.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OtpNet;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed partial class AgentTests
{
    // HTTPS, identity, authorization, directory and journal are real. Only the Agent
    // exchange is local so rejected confirmations can be checked for zero dispatches.
    private sealed class WorldEndpointAgent(GameDirectory directory, ServiceGrant grant, TimeProvider clock) : IGameAgent
    {
        public AgentSession Link { get; } = directory.Open(
            new(directory.Controller.Scope, PeerRole.Agent, $"agent-{grant.NodeId[^1]}"), grant.NodeId, Guid.NewGuid());
        internal List<Guid> Calls { get; } = [];
        private long _sequence;
        private ServiceHello _hello = new(new(directory.Controller.Scope, grant.Role, grant.ServiceId),
            Guid.NewGuid(), 1, grant.Allowed);

        internal void Publish(bool replace = false)
        {
            if (replace) _hello = _hello with { ProcessId = Guid.NewGuid(), Generation = _hello.Generation + 1 };
            var entry = new ServiceObservation(grant.ServiceId, new string(grant.ServiceId[^1], 64),
                grant.Digest, _hello.Generation, _hello.ProcessId, true, true, _hello);
            var report = new DirectoryReport(Link.BootId, Link.SessionId, [entry], []);
            Assert.Equal(DirectoryUpdate.Accepted, directory.Apply(Link, new GameEnvelope(GameWire.Version,
                "directory.snapshot", 1, Link.Agent, directory.Controller, Guid.NewGuid(), Guid.NewGuid(),
                clock.GetUtcNow().AddSeconds(10), directory.AssignmentRevision, GameWire.WritePayload(report),
                Sequence: ++_sequence)));
        }

        public Task<GameEnvelope> ExchangeAsync(GameEnvelope frame, CancellationToken token)
        {
            Calls.Add(frame.OperationId!.Value);
            Assert.Equal("host.restart", frame.Kind);
            var order = GameWire.ReadPayload<HostRestart>(frame);
            Assert.Equal(Link, order.Target.Link);
            Assert.Equal(grant.ServiceId, order.Target.Service.Id);
            var result = new HostResult(frame.OperationId.Value, Names.Hash(order), HostOutcome.Succeeded, Recorded: true);
            return Task.FromResult(new GameEnvelope(GameWire.Version, "host.result", 1, Link.Agent, directory.Controller,
                Guid.NewGuid(), frame.CorrelationId, clock.GetUtcNow().AddSeconds(10), frame.AssignmentRevision,
                GameWire.WritePayload(result), frame.OperationId, Generation: frame.Generation));
        }
    }

    private static WebApplication BuildWorldEndpointHost(string root, X509Certificate2 ca, X509Certificate2 server)
    {
        string At(string name) => Path.Combine(root, name);
        // The distributed pilot also starts its v1 listener. Keep it on a separate ephemeral loopback port.
        using var agent = Leaf(ca, true);
        File.WriteAllBytes(At("ca.cer"), ca.Export(X509ContentType.Cert));
        File.WriteAllBytes(At("server.pfx"), server.Export(X509ContentType.Pfx));
        using var publisher = ECDsa.Create();
        var catalog = JsonSerializer.SerializeToUtf8Bytes(Pilot());
        File.WriteAllBytes(At("catalog.json"), catalog);
        File.WriteAllText(At("publisher.pem"), publisher.ExportSubjectPublicKeyInfoPem());
        File.WriteAllBytes(At("catalog.sig"), publisher.SignData(catalog, HashAlgorithmName.SHA256,
            DSASignatureFormat.Rfc3279DerSequence));
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Development", ContentRootPath = root,
            ApplicationName = typeof(ControlHost).Assembly.GetName().Name
        });
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(server)));
        var config = builder.Configuration;
        config.Sources.Clear();
        config.AddInMemoryCollection();
        config["ConnectionStrings:LocalState"] = $"Data Source={At("state.db")};Pooling=False";
        config["Identity:KeyDirectory"] = At("keys");
        config["Identity:RequireMfa"] = "true";
        config["Infrastructure:Enabled"] = "true";
        config["Infrastructure:ServerPfx"] = At("server.pfx");
        config["Infrastructure:ClientCa"] = At("ca.cer");
        config["Infrastructure:Nodes:alpha"] = agent.GetCertHashString(HashAlgorithmName.SHA256);
        config["Infrastructure:Port"] = "0";
        config["Infrastructure:Address"] = "127.0.0.1";
        config["Infrastructure:Directory"] = root;
        config["Infrastructure:Catalog"] = root;
        config["Permissions:1"] = "services.read,agents.read,agents.control,services.start,services.stop,audit.read";
        return ControlHost.Build(builder);
    }

    [Fact]
    public async Task GameWorldOverHttpsAndMfaBindsApprovalToOperatorAndInventory()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var folder = Directory.CreateTempSubdirectory("game-world-");
        try
        {
            using var key = ECDsa.Create();
            var root = new CertificateRequest("CN=World test CA", key, HashAlgorithmName.SHA256);
            root.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            using var ca = root.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
            using var server = Leaf(ca, false);
            await using var app = BuildWorldEndpointHost(folder.FullName, ca, server);
            await ControlHost.Prepare(app.Services, true);
            var accounts = app.Services.GetRequiredService<Accounts>();
            const string password = "Test operator password-2026!";
            var alice = await accounts.Provision("alice", 1, password, ct);
            var bob = await accounts.Provision("bob", 1, password, ct);
            var yaml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Europe.v2.example.yaml"));
            var world = new InstalledWorld(new("lab", "europe"), 0, Names.Hash(yaml), "runtime-lab-2",
                "game-database", Names.Hash("policy"), [new("node-a", 2, 2, 16 << 20), new("node-b", 2, 2, 16 << 20)]);
            _time.Millis = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            ServiceGrant Grant(char id) => new($"host-{id}", $"node-{id}", PeerRole.GameHost,
                Names.Hash(id), Capability.Simulation | Capability.Restart);
            var directory = new GameDirectory(new(world.Scope, PeerRole.Orchestrator, "control"), 7,
                [new("node-a", "agent-a"), new("node-b", "agent-b")], [Grant('a'), Grant('b')], _time);
            var agents = directory.Assignments.Select(g => new WorldEndpointAgent(directory, g, _time)).ToArray();
            foreach (var agent in agents) agent.Publish();
            var restarts = new GameHostRestarts(folder.FullName, directory,
                id => id == alice || id == bob ? world : null, peer => agents.Single(a => a.Link.Agent == peer), _time);
            GameWorldEndpoints.Map(app, restarts, yaml);
            await ControlHost.Prepare(app.Services, false);
            await app.StartAsync(ct);
            var issuer = new Uri(app.Urls.Single());
            HttpClient Client() => new(new HttpClientHandler
            {
                AllowAutoRedirect = false, UseProxy = false,
                ServerCertificateCustomValidationCallback = (_, peer, _, _) => server.Equals(peer)
            }) { BaseAddress = new Uri(issuer, "/infrastructure/v2/game-hosts/") };
            using var a = Client();
            using var b = Client();
            async Task Login(HttpClient client, string name)
            {
                var secret = (await accounts.Enroll(name, ct)).Split("secret=")[1].Split('&')[0];
                var otp = new Totp(Base32Encoding.ToBytes(secret)).ComputeTotp();
                var grant = await NativeLogin.AuthorizeAsync(client, issuer, name, password, otp, ct);
                client.DefaultRequestHeaders.Authorization = new("Bearer", grant.Access);
            }
            async Task<JsonElement> Request(HttpClient client, string path, object? body = null,
                HttpStatusCode expected = HttpStatusCode.OK)
            {
                using var response = body == null ? await client.GetAsync(path, ct)
                    : await client.PostAsJsonAsync(path, body, ct);
                Assert.Equal(expected, response.StatusCode);
                if (expected != HttpStatusCode.OK) return default;
                var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
                if (path is not ("preview" or "preview-host")) Assert.DoesNotContain("\"approval\"", json.GetRawText());
                return json;
            }
            static object Confirm(JsonElement plan) => new
            {
                planId = plan.GetProperty("planId").GetGuid(), approval = plan.GetProperty("approval").GetString()
            };

            await Request(a, "draft", expected: HttpStatusCode.Unauthorized);
            await Request(a, "preview", new { yaml }, HttpStatusCode.Unauthorized);
            var selected = new { yaml, service = "host-b" };
            await Request(a, "preview-host", selected, HttpStatusCode.Unauthorized);
            await Login(a, "alice");
            await Login(b, "bob");
            Assert.Equal(yaml, await a.GetStringAsync("draft", ct));
            await Request(a, "preview", selected, HttpStatusCode.BadRequest);
            await Request(a, "preview-host", new { yaml }, HttpStatusCode.BadRequest);
            await Request(a, "preview-host", new { yaml, service = (string?)null }, HttpStatusCode.BadRequest);
            await Request(a, "preview-host", new { yaml, service = new[] { "host-b" } }, HttpStatusCode.BadRequest);
            foreach (var service in new[] { "", "*", "host-a ", "host-c", "population" })
                await Request(a, "preview-host", new { yaml, service }, HttpStatusCode.Conflict);
            Assert.Empty((await Request(a, "history")).EnumerateArray());
            await Request(a, "preview", new { yaml = yaml.Replace("4open.io/v2", "4open.io/v1") }, HttpStatusCode.Conflict);
            await Request(a, "preview", new { yaml = yaml + "\n# different revision" }, HttpStatusCode.Conflict);
            var stale = await Request(a, "preview", new { yaml });
            var staleId = stale.GetProperty("planId").GetGuid();
            Assert.Equal("Preview", stale.GetProperty("phase").GetString());
            Assert.Equal(alice, stale.GetProperty("operatorId").GetGuid());
            Assert.True(GameDirectory.Digest(stale.GetProperty("approval").GetString()));
            await Request(a, $"status/{staleId}");
            await Request(b, "confirm", Confirm(stale), HttpStatusCode.Forbidden);
            await Request(b, $"status/{staleId}", expected: HttpStatusCode.Forbidden);
            await Request(b, "verify", new { planId = staleId }, HttpStatusCode.Forbidden);
            Assert.Empty((await Request(b, "history")).EnumerateArray());
            agents[1].Publish(replace: true);
            await Request(a, "confirm", Confirm(stale), HttpStatusCode.Conflict);
            Assert.All(agents, agent => Assert.Empty(agent.Calls));

            // Renew both ten-second leases without changing either route. Only the plan expires.
            var expiring = await Request(a, "preview", new { yaml });
            var routes = directory.Discover(Capability.Restart);
            for (int i = 0; i < 6; ++i)
            {
                _time.Millis += 5_000;
                foreach (var agent in agents) agent.Publish();
            }
            Assert.Equal(expiring.GetProperty("expiresAt").GetDateTimeOffset(), _time.GetUtcNow());
            Assert.Equal(routes, directory.Discover(Capability.Restart));
            await Request(a, "confirm", Confirm(expiring), HttpStatusCode.Conflict);
            Assert.All(agents, agent => Assert.Empty(agent.Calls));

            // Fill the history page before adding the final plan and another operator's row.
            for (var i = 0; i < 18; ++i) restarts.Preview(alice, yaml);
            var plan = await Request(a, "preview", new { yaml });
            var id = plan.GetProperty("planId").GetGuid();
            var approval = plan.GetProperty("approval").GetString();
            Assert.Equal(2, plan.GetProperty("targets")[1].GetProperty("generation").GetInt64());
            await Request(a, "confirm", new { planId = id }, HttpStatusCode.BadRequest);
            await Request(a, "confirm", new { planId = id, approval, operatorId = bob }, HttpStatusCode.BadRequest);
            var duplicate = $$"""{"planId":"{{id}}","approval":"{{approval}}","approval":"{{approval}}"}""";
            using var content = new StringContent(duplicate, Encoding.UTF8, "application/json");
            using var rejected = await a.PostAsync("confirm", content, ct);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            await Request(a, "confirm", new { planId = id, approval = Names.Hash("wrong") }, HttpStatusCode.Conflict);
            var rights = app.Configuration["Permissions:1"];
            app.Configuration["Permissions:1"] = "services.read,agents.read,audit.read";
            await Request(a, "confirm", Confirm(plan), HttpStatusCode.Forbidden);
            await Request(a, "preview-host", selected, HttpStatusCode.Forbidden);
            await Request(a, "history", expected: HttpStatusCode.Forbidden);
            Assert.All(agents, agent => Assert.Empty(agent.Calls));
            app.Configuration["Permissions:1"] = rights;
            var closed = await Request(a, "confirm", Confirm(plan));
            Assert.Equal("Closed", closed.GetProperty("phase").GetString());
            var targets = closed.GetProperty("targets");
            Assert.Equal(agents.Length, targets.GetArrayLength());
            for (int i = 0; i < agents.Length; i++)
            {
                Assert.Equal("Succeeded", targets[i].GetProperty("outcome").GetString());
                Assert.Equal(targets[i].GetProperty("operationId").GetGuid(), Assert.Single(agents[i].Calls));
            }
            Assert.True(JsonElement.DeepEquals(closed, await Request(a, $"status/{id}")));
            Assert.True(JsonElement.DeepEquals(closed, await Request(a, "verify", new { planId = id })));
            await Request(a, "confirm", Confirm(plan), HttpStatusCode.Conflict);
            await Request(b, "preview", new { yaml });
            var history = await Request(a, "history");
            Assert.Equal(20, history.GetArrayLength());
            Assert.True(JsonElement.DeepEquals(closed, history[0]));
            Assert.All(history.EnumerateArray(), entry => Assert.Equal(alice, entry.GetProperty("operatorId").GetGuid()));
            var other = Assert.Single((await Request(b, "history")).EnumerateArray());
            Assert.Equal(bob, other.GetProperty("operatorId").GetGuid());
            Assert.All(agents, agent => Assert.Single(agent.Calls));

            var staleSingle = await Request(a, "preview-host", selected);
            agents[0].Publish(replace: true);
            await Request(a, "confirm", Confirm(staleSingle), HttpStatusCode.Conflict);
            var single = await Request(a, "preview-host", selected);
            var singleId = single.GetProperty("planId").GetGuid();
            var target = Assert.Single(single.GetProperty("targets").EnumerateArray());
            Assert.Equal("host-b", target.GetProperty("service").GetString());
            Assert.Equal("node-b", target.GetProperty("node").GetString());
            Assert.Equal(alice, single.GetProperty("operatorId").GetGuid());
            Assert.True(GameDirectory.Digest(single.GetProperty("approval").GetString()));
            await Request(b, "confirm", Confirm(single), HttpStatusCode.Forbidden);
            await Request(a, "confirm", new { planId = singleId, approval }, HttpStatusCode.Conflict);
            Assert.All(agents, agent => Assert.Single(agent.Calls));
            var completed = await Request(a, "confirm", Confirm(single));
            Assert.Equal("Closed", completed.GetProperty("phase").GetString());
            var step = Assert.Single(completed.GetProperty("targets").EnumerateArray());
            Assert.Equal("Succeeded", step.GetProperty("outcome").GetString());
            Assert.Equal(target.GetProperty("operationId").GetGuid(), step.GetProperty("operationId").GetGuid());
            Assert.True(JsonElement.DeepEquals(completed, await Request(a, $"status/{singleId}")));
            Assert.True(JsonElement.DeepEquals(completed, await Request(a, "verify", new { planId = singleId })));
            Assert.Single(agents[0].Calls);
            Assert.Equal(2, agents[1].Calls.Count);
            Assert.Equal(step.GetProperty("operationId").GetGuid(), agents[1].Calls[1]);
            await using var db = await app.Services.GetRequiredService<IDbContextFactory<ControlDb>>().CreateDbContextAsync(ct);
            var audit = await db.Audit.Where(row => row.OperatorId == alice && row.OperationId == singleId).ToArrayAsync(ct);
            Assert.Single(audit, row => row.Action == "GameHost.Preview" && row.Outcome == "Prepared");
            Assert.Single(audit, row => row.Action == "GameHost.Confirm" && row.Outcome == "Succeeded");
            await app.StopAsync(ct);
        }
        finally { folder.Delete(true); }
    }
}
