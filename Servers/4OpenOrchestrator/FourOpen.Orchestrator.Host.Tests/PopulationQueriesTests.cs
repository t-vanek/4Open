using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FourOpen.Admin.Client;
using FourOpen.Communication;
using FourOpen.Communication.GameHost;
using FourOpen.Game.Configuration;
using FourOpen.Orchestrator.Host.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using OtpNet;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed partial class AgentTests
{
    private static string PopulationYaml =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Europe.v2.example.yaml"));
    private static readonly GameScope PopulationScope = new("lab", "europe");

    // Keep discovery, leases, wire validation and request deadlines real. Only the Agent
    // connection is simulated, so we can suspend delivery after the reply was produced.
    private sealed class PopulationPeer : IGameAgent
    {
        private readonly TimeProvider _clock;
        private readonly string _digest = Names.Hash("population");
        private readonly ServiceHello _hello = new(new(PopulationScope, PeerRole.Population, "population"),
            Guid.NewGuid(), 1, Capability.Population);

        internal GameDirectory Directory { get; }
        internal PopulationQueries Queries { get; }
        public AgentSession Link { get; private set; }
        internal int Calls { get; private set; }
        internal long AgeMs { get; set; } = 250;
        internal TaskCompletionSource? Hold { get; set; }
        internal Action? BeforeDelivery { get; set; }

        internal PopulationPeer(TimeProvider clock)
        {
            _clock = clock;
            Directory = new GameDirectory(new(PopulationScope, PeerRole.Orchestrator, "control"), 7,
                [new("node-c", "agent-c")],
                [new("population", "node-c", PeerRole.Population, _digest, Capability.Population)], clock);
            Link = Directory.Open(new(PopulationScope, PeerRole.Agent, "agent-c"), "node-c", Guid.NewGuid());
            Publish(Link, _hello, 1);
            Queries = new PopulationQueries(Directory, peer => peer == Link.Agent ? this : null, clock);
        }

        private void Publish(AgentSession link, ServiceHello hello, long sequence)
        {
            var service = new ServiceObservation(hello.Identity.Id, new string('c', 64), _digest,
                hello.Generation, hello.ProcessId, true, true, hello);
            var snapshot = new DirectoryReport(link.BootId, link.SessionId, [service], []);
            var report = new GameEnvelope(GameWire.Version, "directory.snapshot", 1, link.Agent, Directory.Controller,
                Guid.NewGuid(), Guid.NewGuid(), _clock.GetUtcNow().AddSeconds(10), Directory.AssignmentRevision,
                GameWire.WritePayload(snapshot), Sequence: sequence);
            Assert.Equal(DirectoryUpdate.Accepted, Directory.Apply(link, report));
        }

        internal void ReplaceProcess() =>
            Publish(Link, _hello with { Generation = 2, ProcessId = Guid.NewGuid() }, 2);

        internal void ReplaceSession() =>
            Publish(Directory.Open(Link.Agent, Link.NodeId, Link.BootId), _hello, 1);

        internal void ChangeLink() => Link = Link with { SessionId = Guid.NewGuid() };

        public async Task<GameEnvelope> ExchangeAsync(GameEnvelope frame, CancellationToken token)
        {
            Calls++;
            GameWire.Validate(frame, Directory.Controller, Link.Agent, _clock.GetUtcNow());
            var route = Assert.Single(Directory.Discover(Capability.Population));
            var query = PopulationQuery.Read(frame, route);
            var result = query.Respond(frame, new("lab", "europe", query.Channel, "Complete", 0, 2, 2, AgeMs));
            BeforeDelivery?.Invoke();
            if (Hold != null) await Hold.Task.WaitAsync(token);
            return result;
        }
    }

    [Theory]
    [InlineData(99, true)]
    [InlineData(100, false)]
    [InlineData(101, false)]
    public async Task PopulationQueriesIncludeRoundTripInTheExclusiveSampleAgeLimit(int transitMs, bool fresh)
    {
        var world = GameWorldManifest.Read(PopulationYaml);
        var age = Assert.Single(world.Spec.Services).Settings.MaxSampleAgeSeconds * 1000L - 100;
        var peer = new PopulationPeer(_time) { AgeMs = age, BeforeDelivery = () => _time.Millis += transitMs };
        var actual = await peer.Queries.ReadAsync(world, 2, default);
        var expected = fresh ? new PopulationView("lab", "europe", 2, "Complete", 0, 2, 2, age + transitMs)
            : PopulationView.Unknown(PopulationScope, 2);
        Assert.Equal(expected, actual);
        Assert.Equal(1, peer.Calls);
    }

    [Theory]
    [InlineData("lost-reply")]
    [InlineData("disconnect")]
    [InlineData("process")]
    [InlineData("session")]
    [InlineData("link")]
    [InlineData("deadline")]
    public async Task PopulationQueriesDiscardRepliesThatLostTheirAuthorityInFlight(string change)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peer = new PopulationPeer(_time) { Hold = gate };
        var pending = peer.Queries.ReadAsync(GameWorldManifest.Read(PopulationYaml), 1, default);
        Assert.Equal(1, peer.Calls);
        Assert.False(pending.IsCompleted);
        switch (change)
        {
            case "lost-reply": gate.SetException(new IOException("Agent disconnected")); break;
            case "disconnect": peer.Directory.Close(peer.Link); break;
            case "process": peer.ReplaceProcess(); break;
            case "session": peer.ReplaceSession(); break;
            case "link": peer.ChangeLink(); break;
            case "deadline": _time.Millis += 3_000; break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }
        gate.TrySetResult();
        Assert.Equal(PopulationView.Unknown(PopulationScope, 1), await pending);
    }

    [Fact]
    public async Task PopulationQueriesRejectUninstalledChannelsAndExpiredDiscoveryWithoutContactingAnAgent()
    {
        var world = GameWorldManifest.Read(PopulationYaml);
        var peer = new PopulationPeer(_time);
        await Assert.ThrowsAsync<InvalidDataException>(() => peer.Queries.ReadAsync(world, 0, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => peer.Queries.ReadAsync(world, 3, default));
        _time.Millis += 10_000;
        Assert.Equal(PopulationView.Unknown(PopulationScope, 1), await peer.Queries.ReadAsync(world, 1, default));
        Assert.Equal(0, peer.Calls);
    }

    [Fact]
    public async Task PopulationQueriesDistinguishAnUnavailableLinkFromOperatorCancellation()
    {
        var peer = new PopulationPeer(_time);
        var queries = new PopulationQueries(peer.Directory, _ => throw new IOException("Agent disconnected"), _time);
        var world = GameWorldManifest.Read(PopulationYaml);
        Assert.Equal(PopulationView.Unknown(PopulationScope, 1),
            await queries.ReadAsync(world, 1, CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            queries.ReadAsync(world, 1, new CancellationToken(canceled: true)));
        Assert.Equal(0, peer.Calls);
    }

    [Fact]
    public async Task PopulationQueriesRecheckDiscoveryAfterConnectingAndBeforeDispatch()
    {
        var peer = new PopulationPeer(_time);
        var queries = new PopulationQueries(peer.Directory, _ =>
        {
            peer.ReplaceProcess();
            return peer;
        }, _time);
        var result = await queries.ReadAsync(GameWorldManifest.Read(PopulationYaml), 1, default);
        Assert.Equal(PopulationView.Unknown(PopulationScope, 1), result);
        Assert.Equal(0, peer.Calls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PopulationQueriesEndpointHonorsTheInstalledChannelsAndCurrentPermissions(
        bool enabled, bool includesZero)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var folder = Directory.CreateTempSubdirectory("population-endpoint-");
        try
        {
            using var key = ECDsa.Create();
            var root = new CertificateRequest("CN=Population test CA", key, HashAlgorithmName.SHA256);
            root.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            using var ca = root.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
            using var server = Leaf(ca, false);
            await using var app = BuildWorldEndpointHost(folder.FullName, ca, server);
            await ControlHost.Prepare(app.Services, true);
            var accounts = app.Services.GetRequiredService<Accounts>();
            const string password = "Test operator password-2026!";
            var alice = await accounts.Provision("alice", 1, password, ct);
            var yaml = includesZero ? PopulationYaml.Replace("channels: [1, 2]", "channels: [0, 1, 2]") : PopulationYaml;
            var world = new InstalledWorld(PopulationScope, 0, Names.Hash(yaml), "runtime-lab-2",
                "game-database", Names.Hash("policy"), [new("node-c", 2, 2, 16 << 20)]);
            var peer = new PopulationPeer(_time);
            bool assigned = true;
            var restarts = new GameHostRestarts(folder.FullName, peer.Directory,
                id => assigned && id == alice ? world : null, _ => throw new InvalidOperationException(), _time);
            GameWorldEndpoints.Map(app, restarts, yaml, enabled ? peer.Queries : null);
            await ControlHost.Prepare(app.Services, false);
            await app.StartAsync(ct);
            var issuer = new Uri(app.Urls.Single());
            using var client = new HttpClient(new HttpClientHandler
            {
                AllowAutoRedirect = false, UseProxy = false,
                ServerCertificateCustomValidationCallback = (_, certificate, _, _) => server.Equals(certificate)
            }) { BaseAddress = new Uri(issuer, "/infrastructure/v2/game-hosts/population/") };

            async Task Reject(string path, HttpStatusCode code)
            {
                using var response = await client.GetAsync(path, ct);
                Assert.Equal(code, response.StatusCode);
                Assert.DoesNotContain("knownPlayers", await response.Content.ReadAsStringAsync(ct));
            }

            if (enabled) await Reject("1", HttpStatusCode.Unauthorized);
            var secret = (await accounts.Enroll("alice", ct)).Split("secret=")[1].Split('&')[0];
            var otp = new Totp(Base32Encoding.ToBytes(secret)).ComputeTotp();
            var grant = await NativeLogin.AuthorizeAsync(client, issuer, "alice", password, otp, ct);
            client.DefaultRequestHeaders.Authorization = new("Bearer", grant.Access);
            if (!enabled)
            {
                await Reject("1", HttpStatusCode.NotFound);
                Assert.Equal(0, peer.Calls);
            }
            else
            {
                foreach (var channel in new[] { "-1", "3", "256", "257" }) await Reject(channel, HttpStatusCode.BadRequest);
                if (!includesZero) await Reject("0", HttpStatusCode.BadRequest);
                assigned = false;
                await Reject("1", HttpStatusCode.Forbidden);
                assigned = true;
                Assert.Equal(0, peer.Calls);
                using var response = await client.GetAsync(includesZero ? "0" : "2", ct);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.True(response.Headers.CacheControl?.NoStore);
                Assert.Equal(new PopulationView("lab", "europe", (byte)(includesZero ? 0 : 2), "Complete", 0, 2, 2, 250),
                    await response.Content.ReadFromJsonAsync<PopulationView>(ct));

                peer.BeforeDelivery = () => assigned = false;
                await Reject("1", HttpStatusCode.Forbidden);
                assigned = true;
                peer.BeforeDelivery = () => app.Configuration["Permissions:1"] = "services.read,agents.read";
                await Reject("1", HttpStatusCode.Forbidden);
                await Reject("1", HttpStatusCode.Forbidden);
                Assert.Equal(3, peer.Calls);
            }
            await app.StopAsync(ct);
        }
        finally { folder.Delete(true); }
    }
}
