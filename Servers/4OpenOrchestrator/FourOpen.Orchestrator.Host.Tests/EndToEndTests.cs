using Microsoft.Data.SqlClient;
using OtpNet;
using FourOpen.Orchestrator.Core.Control;
using FourOpen.Orchestrator.Protocol;
using System.Diagnostics;
using Xunit.Abstractions;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using FourOpen.Admin.Client;
using FourOpen.Admin.Client.Discovery;
using FourOpen.Orchestrator.Contracts.V2;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed class EndToEndTests(ITestOutputHelper output)
{
    private const string Password = "an apostrophe ' is valid; -- in a password";

    [Fact]
    public Task BrowserPkceWebsocketConcurrencyAuditAndRevocation() => Exercise(null);

    [SandboxFact]
    public Task SqlServerRoundTrip() => Exercise(Environment.GetEnvironmentVariable("TCONTROL_TEST_SQL_SANDBOX"));

    private sealed class SandboxFactAttribute : FactAttribute
    {
        public SandboxFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TCONTROL_TEST_SQL_SANDBOX")))
                Skip = "TCONTROL_TEST_SQL_SANDBOX is not configured.";
        }
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FailFirstRefresh(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public int Attempts;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Interlocked.Increment(ref Attempts) == 1
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))
                : base.SendAsync(request, token);
    }

    // Inject the failure after the actual command transaction but before SignalR writes the reply.
    private sealed class DropConfirmation : IHubFilter
    {
        public Guid? OperationId;
        public TaskCompletionSource<Operation> Committed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<object?> InvokeMethodAsync(HubInvocationContext invocation,
            Func<HubInvocationContext, ValueTask<object?>> next)
        {
            var reply = await next(invocation);
            if (invocation.HubMethodName == nameof(ControlHub.ExecuteServiceAction) &&
                reply is Reply<Operation> { Result: { } operation } && operation.OperationId == OperationId &&
                Committed.TrySetResult(operation))
                invocation.Context.Abort();
            return reply;
        }
    }

    private sealed class TestLink
    {
        public ClientWebSocket? Socket;
        public int FailuresLeft;
        public int Attempts;
        public TaskCompletionSource Retrying { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private async Task Exercise(string? sandbox)
    {
        int seconds = sandbox == null ? 0 : int.Parse(Environment.GetEnvironmentVariable("TCONTROL_LOAD_SECONDS") ?? "0");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(180 + seconds + (ManagedWorldScenario.SlowStop ? 300 : 0)));
        var ct = timeout.Token;
        var dir = Directory.CreateTempSubdirectory("control-v2-");
        string? isolated = sandbox == null ? null : new SqlConnectionStringBuilder(sandbox)
            { InitialCatalog = "TControlTest_" + Guid.NewGuid().ToString("N") }.ConnectionString;
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Windows Schannel needs a key container for the test Kestrel server.
        using var certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null,
            OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Development", ContentRootPath = dir.FullName, ApplicationName = typeof(ControlHost).Assembly.GetName().Name
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ServicePolicies:Rules:0:ServiceId"] = Proto.MakeSvrId(2, Proto.SVRGRP_MAPSVR, 1).ToString(),
            ["ServicePolicies:Rules:0:TargetId"] = Proto.MakeSvrId(2, Proto.SVRGRP_WORLDSVR, 1).ToString(),
            ["ServicePolicies:Rules:0:Kind"] = "RequiresHealthy",
            ["Identity:KeyDirectory"] = Path.Combine(dir.FullName, "keys"),
            ["ServiceGroups:Roles:3"] = "1",
            ["Permissions:4"] = "services.read,services.autostart.write,operations.read.own,agents.read",
            ["Realms:Local:Global"] = isolated,
            ["Realms:Local:Games:2"] = isolated,
            ["ConnectionStrings:ControlState"] = isolated,
            ["ConnectionStrings:LocalState"] = $"Data Source={dir.FullName}/state.db;Pooling=False",
            ["Control:ProcessStateDirectory"] = Path.Combine(dir.FullName, "processes")
        });
        // The agent connection is simulated. Both desktop sessions use the real authenticated hub.
        var node = new AgentOptions { EnvironmentId = "desktop", NodeId = Guid.NewGuid(), NodeName = "P01" };
        var registry = new AgentSessions(node, TimeProvider.System);
        builder.Services.AddSingleton(new AgentProbes(node, registry, TimeProvider.System));
        var drop = new DropConfirmation();
        builder.Services.Configure<HubOptions>(o => o.AddFilter(drop));
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.UseHttps(certificate)));
        try
        {
            await using var app = ControlHost.Build(builder);
            await ControlHost.Prepare(app.Services, true);
            await ControlHost.Prepare(app.Services, true);
            if (sandbox != null)
            {
                await using var agentDb = await app.Services.GetRequiredService<IDbContextFactory<ControlDb>>().CreateDbContextAsync(ct);
                await AgentProbeTests.LostReply(agentDb, ct);
                await agentDb.Database.ExecuteSqlRawAsync("""
                    CREATE TABLE TGROUP(bGroupID tinyint, szName nvarchar(40));
                    INSERT TGROUP VALUES(2,N'Lapiris'),(3,N'Jih');
                    CREATE TABLE TCHANNEL(bGroupID tinyint,bChannel tinyint,szNAME nvarchar(40),bStatus tinyint,wFull smallint,wBusy smallint);
                    INSERT TCHANNEL VALUES(2,1,N'První',1,200,150),(2,2,N'Spánek',2,200,150),(2,3,N'Skrytý',0,200,150);
                    CREATE TABLE TCURRENTUSER(bGroupID tinyint,bChannel tinyint,dwKEY int);
                    INSERT TCURRENTUSER VALUES(2,1,1),(3,1,2);
                    CREATE TABLE TMAPCHART(bGroupID tinyint,wMapID smallint,bServerID tinyint,bChannel tinyint);
                    INSERT TMAPCHART VALUES(2,18,1,1),(3,25,2,2);
                    """, ct);
            }
            int probes = 0;
            var phases = new System.Collections.Concurrent.ConcurrentDictionary<string, double>();
            using var meter = new System.Diagnostics.Metrics.MeterListener();
            meter.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == ControlTelemetry.Name && instrument.Name is "tcontrol.requests" or "tcontrol.service.phase")
                    listener.EnableMeasurementEvents(instrument);
            };
            meter.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                foreach (var tag in tags)
                    if (tag.Key == "method" && tag.Value is "Probe") Interlocked.Add(ref probes, (int)value);
            });
            meter.SetMeasurementEventCallback<double>((_, value, tags, _) =>
            {
                foreach (var tag in tags)
                    if (tag.Key == "phase" && tag.Value is string phase)
                        phases.AddOrUpdate(phase, value, (_, old) => Math.Max(old, value));
            });
            meter.Start();
            var accounts = app.Services.GetRequiredService<Accounts>();
            var aliceId = await accounts.Provision("alice", 1, Password, ct);
            // This database was created for this test alone. Recreate a preview.6 schema
            // with a real operator, then exercise the additive upgrade twice on both providers.
            await using (var old = await app.Services.GetRequiredService<IDbContextFactory<ControlDb>>().CreateDbContextAsync(ct))
            {
                Assert.False(await old.ServiceActionReports.AnyAsync(ct));
                await old.Database.ExecuteSqlRawAsync("DROP TABLE [ServiceActionReports]", ct);
            }
            await ControlHost.Prepare(app.Services, true);
            await ControlHost.Prepare(app.Services, true);
            var bobId = await accounts.Provision("bob", 4, Password, ct);
            var enrollment = new Uri(await accounts.Enroll("bob", ct));
            var secret = QueryHelpers.ParseQuery(enrollment.Query)["secret"].ToString();
            var totp = new Totp(Base32Encoding.ToBytes(secret));
            Assert.Null(await accounts.Authenticate("bob", Password, ct));
            Assert.Null(await accounts.Authenticate("bob", Password, ct, "invalid"));
            var wrong = await accounts.BeginAuthentication("bob", "wrong", ct, binding: "context");
            Assert.Null(wrong.Account);
            Assert.Null(wrong.Challenge);
            var first = await accounts.BeginAuthentication("bob", Password, ct, binding: "context");
            Assert.Null(first.Account);
            Assert.NotNull(first.Challenge);
            Assert.Null(await accounts.CompleteAuthentication(first.Challenge, "other", totp.ComputeTotp(), ct));
            Assert.Null(await accounts.CompleteAuthentication(first.Challenge, "context", totp.ComputeTotp(), ct));
            var clock = new TestClock();
            var timed = ActivatorUtilities.CreateInstance<Accounts>(app.Services, clock);
            var expired = await timed.BeginAuthentication("bob", Password, ct, binding: "context");
            Assert.NotNull(expired.Challenge);
            clock.Now = clock.Now.AddSeconds(91);
            Assert.Null(await timed.CompleteAuthentication(expired.Challenge, "context",
                totp.ComputeTotp(clock.Now.UtcDateTime), ct));
            var retry = await accounts.BeginAuthentication("bob", Password, ct, binding: "context");
            Assert.NotNull(retry.Challenge);
            Assert.Null(await accounts.CompleteAuthentication(retry.Challenge, "context", "invalid", ct));
            Assert.Null(await accounts.CompleteAuthentication(retry.Challenge, "context", totp.ComputeTotp(), ct));
            await accounts.Provision("chris", 7, Password, ct);
            await accounts.Provision("scoped", 3, Password, ct);
            Assert.Null(await accounts.Authenticate("alice' --", Password, ct));
            Assert.Null(await accounts.Authenticate("alice", "wrong' --", ct));
            // Simulate a crash after a durable commit but before the notification, and a pending external effect.
            var malformed = Guid.NewGuid();
            var interrupted = Guid.NewGuid();
            var fenced = Guid.NewGuid();
            var queued = Guid.NewGuid();
            var priorEpoch = Guid.NewGuid();
            var expiredJob = Guid.NewGuid();
            var revoked = Guid.NewGuid();
            var gameInterrupted = Guid.NewGuid();
            var oldPreview = Guid.NewGuid();
            var factory = app.Services.GetRequiredService<IDbContextFactory<ControlDb>>();
            await using (var pending = await factory.CreateDbContextAsync(ct))
            {
                var setting = await pending.Settings.SingleAsync(ct);
                setting.Enabled = true;
                setting.Revision = 8;
                pending.Outbox.Add(new Notification { Revision = 8, Enabled = true });
                pending.Receipts.Add(new Receipt { OperatorId = aliceId, OperationId = interrupted,
                    State = OperationStates.Accepted, Command = "Start/42" });
                pending.Receipts.Add(new Receipt { OperatorId = aliceId, OperationId = gameInterrupted,
                    State = OperationStates.Accepted, Command = $"Announcement/{oldPreview:D}" });
                pending.GameReports.Add(new GameReport { OperatorId = aliceId, OperationId = gameInterrupted,
                    PreviewId = oldPreview, Deliveries = System.Text.Json.JsonSerializer.Serialize(new[]
                        { new GameDelivery(new(1, 42, "Relay"), "Unknown") }) });
                var actor = await pending.Operators.SingleAsync(a => a.Id == aliceId, ct);
                foreach (var id in new[] { queued, fenced })
                {
                    pending.Receipts.Add(new Receipt { OperatorId = aliceId, OperationId = id,
                        State = OperationStates.Accepted, Command = "Start/42" });
                    pending.Dispatches.Add(new Dispatch { OperatorId = aliceId, OperationId = id, Role = 1,
                        Stamp = actor.Stamp, Started = id == fenced, Action = "Start", ServiceId = 42 });
                }
                var accepted = DateTimeOffset.UtcNow.AddMinutes(-1);
                foreach (var id in new[] { priorEpoch, expiredJob, revoked })
                {
                    var epoch = id == priorEpoch ? Guid.NewGuid() : app.Services.GetRequiredService<Projection>().ServerEpoch;
                    var now = DateTimeOffset.UtcNow;
                    var plan = new ServiceActionPlan(Guid.NewGuid(), epoch, now.AddSeconds(30), 42, "Start", null,
                        new(true, 8), false, [new(42, "test", 1, 1, true, true, true, false, 0, Guid.NewGuid(), null, null, null)], 0);
                    pending.Receipts.Add(new Receipt { OperatorId = aliceId, OperationId = id,
                        State = OperationStates.Accepted, Command = "Start/42" });
                    pending.Dispatches.Add(new Dispatch { OperatorId = aliceId, OperationId = id, Role = 1,
                        Stamp = id == revoked ? Guid.NewGuid() : actor.Stamp, Action = "Start", ServiceId = 42 });
                    pending.ServiceActionReports.Add(new ServiceActionRecord { OperatorId = aliceId, OperationId = id,
                        PlanId = plan.PlanId, PlanJson = System.Text.Json.JsonSerializer.Serialize(plan),
                        AcceptedUtc = accepted, ExecuteByUtc = now.AddSeconds(id == expiredJob ? -1 : 30) });
                }
                Assert.DoesNotContain(secret, (await pending.Factors.SingleAsync(f => f.OperatorId == bobId, ct)).ProtectedKey);
                await pending.SaveChangesAsync(ct);
            }
            // Simulate preview.7 and an idempotent retry of the offline upgrade.
            await using (var old = await factory.CreateDbContextAsync(ct))
                await old.Database.ExecuteSqlRawAsync("DROP TABLE ServiceHistoryIndex", ct);
            await ControlHost.Prepare(app.Services, true);
            await ControlHost.Prepare(app.Services, true);
            await using (var migrated = await factory.CreateDbContextAsync(ct))
                Assert.Equal(3, await migrated.ServiceHistoryIndex.CountAsync(ct));
            await ControlHost.Prepare(app.Services, false);
            await using (var recovered = await factory.CreateDbContextAsync(ct))
            {
                // Neither legacy operation can prove its full footprint. Review both before resuming.
                var holds = await recovered.ServiceReservations.ToListAsync(ct);
                Assert.Equal(2, holds.Count);
                Assert.All(holds, row => Assert.Equal(ServiceReservation.EnvironmentHold, row.ResourceId));
                await ServiceReservations.ReleaseChecked(recovered, aliceId, interrupted);
                await ServiceReservations.ReleaseChecked(recovered, aliceId, fenced);
            }
            await ControlHost.Prepare(app.Services, false);
            await using (var damaged = await factory.CreateDbContextAsync(ct))
            {
                var job = await damaged.Dispatches.SingleAsync(j => j.OperationId == priorEpoch, ct);
                var report = await damaged.ServiceActionReports.SingleAsync(r => r.OperationId == priorEpoch, ct);
                // Simulate corruption after the offline history migration, ahead of the other jobs.
                damaged.Receipts.Add(new Receipt { OperatorId = aliceId, OperationId = malformed,
                    State = OperationStates.Accepted, Command = "Start/42" });
                damaged.Dispatches.Add(new Dispatch { OperatorId = aliceId, OperationId = malformed,
                    Action = job.Action, ServiceId = job.ServiceId, EnqueuedUtc = 1 });
                var bad = new ServiceActionRecord { OperatorId = aliceId, OperationId = malformed,
                    PlanId = Guid.NewGuid(), PlanJson = "{", AcceptedUtc = report.AcceptedUtc, ExecuteByUtc = report.ExecuteByUtc };
                damaged.ServiceActionReports.Add(bad);
                var snapshot = System.Text.Json.JsonSerializer.Deserialize<ServiceActionPlan>(report.PlanJson)!;
                damaged.ServiceHistoryIndex.AddRange(HistoryEntry.From(bad, snapshot with { PlanId = bad.PlanId }));
                await damaged.SaveChangesAsync(ct);
            }
            await app.StartAsync(ct);
            try
            {
                var server = new Uri(app.Urls.Single());
                using var http = new HttpClient(new HttpClientHandler
                {
                    AllowAutoRedirect = false,
                    ServerCertificateCustomValidationCallback = (_, cert, _, _) => certificate.Equals(cert)
                });
                string bobCode = "";
                async Task<BrowserLogin.Grant> SignIn(string login)
                {
                    var (url, state, verifier) = BrowserLogin.Begin(server);
                    var html = await http.GetStringAsync(url, ct);
                    var form = Regex.Matches(html, "type=\"hidden\" name=\"([^\"]+)\" value=\"([^\"]*)\"")
                        .ToDictionary(m => m.Groups[1].Value, m => WebUtility.HtmlDecode(m.Groups[2].Value));
                    form["operator"] = login;
                    form["password"] = Password;
                    if (login == "Bob") form["otp"] = bobCode = totp.ComputeTotp();
                    using var response = await http.PostAsync(new Uri(server, "/connect/authorize"), new FormUrlEncodedContent(form), ct);
                    Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
                    var location = response.Headers.Location!;
                    Assert.Equal(BrowserLogin.Redirect, location.GetLeftPart(UriPartial.Path));
                    var query = QueryHelpers.ParseQuery(location.Query);
                    Assert.Equal(state, query["state"].ToString());
                    return await BrowserLogin.ExchangeAsync(http, server, verifier, query["code"].ToString(), ct);
                }
                var aliceLink = new TestLink();
                Task<AdminSessionV2> Connect(Func<string> accessToken, TestLink? link = null, bool binary = true) => AdminSessionV2.ConnectAsync(server,
                    () => Task.FromResult<string?>(accessToken()), o =>
                    {
                        if (link != null)
                        {
                            o.WebSocketFactory = async (context, cancellation) =>
                            {
                                Interlocked.Increment(ref link.Attempts);
                                if (Interlocked.Decrement(ref link.FailuresLeft) >= 0)
                                {
                                    link.Retrying.TrySetResult();
                                    throw new WebSocketException("Test transport offline");
                                }
                                var socket = new ClientWebSocket();
                                socket.Options.RemoteCertificateValidationCallback = (_, cert, _, _) => certificate.Equals(cert);
                                socket.Options.SetRequestHeader("Authorization", "Bearer " + accessToken());
                                await socket.ConnectAsync(new UriBuilder(context.Uri) { Scheme = "wss" }.Uri, cancellation);
                                link.Socket = socket;
                                return socket;
                            };
                            return;
                        }
                        o.WebSocketConfiguration = ws => ws.RemoteCertificateValidationCallback =
                            (_, cert, _, _) => certificate.Equals(cert);
                        o.HttpMessageHandlerFactory = _ => new HttpClientHandler
                        {
                            ServerCertificateCustomValidationCallback = (_, cert, _, _) => certificate.Equals(cert)
                        };
                    }, ct, binary);

                var resolver = new ControlServerResolver(new([new("Lab", [server.AbsoluteUri])]), http,
                    (_, _) => throw new InvalidOperationException(), TimeSpan.FromSeconds(10));
                var discovered = await resolver.DiscoverAsync(cancellationToken: ct);
                Assert.Equal(server, discovered.Server!.Issuer);
                var deniedNative = await Assert.ThrowsAsync<ControlException>(() =>
                    NativeLogin.AuthorizeAsync(http, server, "Bob", Password, "", ct));
                Assert.Equal("InvalidCredentials", deniedNative.Code);
                var aliceGrant = await SignIn("Alice");

                var projection = app.Services.GetRequiredService<Projection>();
                while (projection.Current == null) await Task.Delay(50, ct);
                await using var alice = await Connect(() => aliceGrant.Access, aliceLink);
                var prompts = 0;
                var bobGrant = await NativeLogin.AuthorizeAsync(http, discovered.Server.Issuer, "Bob", Password, "", ct,
                    _ => { prompts++; return Task.FromResult(bobCode = totp.ComputeTotp()); });
                Assert.Equal(1, prompts);
                await using var bob = await Connect(() => bobGrant.Access, binary: false);
                // A real framed TCP report must propagate through the projection to both hub codecs.
                var mailbox = app.Services.GetRequiredService<ControlMailbox>();
                var mapId = Proto.MakeSvrId(2, Proto.SVRGRP_MAPSVR, 1);
                using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    limit.CancelAfter(TimeSpan.FromSeconds(25));
                    await using (var map = await GamePeer.Connect(mailbox, 2, Proto.SVRGRP_MAPSVR, limit.Token))
                    {
                        await map.ReportUsers(128, limit.Token);
                        foreach (var reader in new[] { alice, bob })
                        {
                            MonitoringFrame frame;
                            while ((frame = reader.ReadMonitoring()).Source != MonitoringSource.Live ||
                                   !frame.Samples.ContainsKey(mapId)) await Task.Delay(50, limit.Token);
                            var monitored = frame.Services[mapId];
                            Assert.Equal("MonitorOnly", monitored.ControlMode);
                            Assert.NotNull(monitored.ConnectedAtUtc);
                            Assert.Equal(1L, monitored.LinkGeneration);
                            Assert.Equal(monitored.LinkGeneration, frame.Samples[mapId].LinkGeneration);
                            Assert.Equal(128u, frame.Samples[mapId].Users);
                            Assert.True(frame.HasObservation);
                            Assert.Equal(CheckState.Missing, Assert.Single(frame.Advice[mapId].Checks).State);
                            Assert.Equal(Recommendation.Degraded, frame.Advice[mapId].Recommendation);
                            Assert.Equal(ServiceResponse.Healthy, ServiceHealthEvaluator.Evaluate(frame, monitored).Response);
                            Assert.NotNull(reader.State.Latest.CapturedAtUtc);
                            Assert.NotNull(reader.State.Latest.LastMonitorCycleUtc);
                        }
                    }
                    await using (var world = await GamePeer.Connect(mailbox, 2, Proto.SVRGRP_WORLDSVR, limit.Token))
                    {
                        var worldId = Proto.MakeSvrId(2, Proto.SVRGRP_WORLDSVR, 1);
                        await using var log = await GamePeer.Connect(mailbox, 0, Proto.SVRGRP_LOG, limit.Token);
                        await using var login = await GamePeer.Connect(mailbox, 0, Proto.SVRGRP_LOGINSVR, limit.Token);
                        await using var patch = await GamePeer.Connect(mailbox, 0, Proto.SVRGRP_PATCHSVR, limit.Token);
                        await Task.WhenAll(world.ReportUsers(42, limit.Token), log.ReportUsers(0, limit.Token),
                            login.ReportUsers(0, limit.Token), patch.ReportUsers(0, limit.Token));
                        foreach (var reader in new[] { alice, bob })
                        {
                            MonitoringFrame frame;
                            while ((frame = reader.ReadMonitoring()).Source != MonitoringSource.Live ||
                                   !frame.Samples.ContainsKey(worldId) || frame.GlobalServices.Count() < 3 ||
                                   frame.GlobalServices.Any(s => !frame.Samples.ContainsKey(s.Id))) await Task.Delay(50, limit.Token);
                            Assert.True(reader.SupportsRealms);
                            var realm = await reader.GetRealmAsync(2, limit.Token);
                            if (isolated == null) Assert.Equal(DirectoryState.NotConfigured,realm.ChannelState);
                            else
                            {
                                Assert.Equal("Lapiris",realm.Name);
                                Assert.Equal(new RealmChannel(1,"První",1,200,150,1),realm.Channels[0]);
                                Assert.Equal(new RealmChannel(2,"Spánek",2,200,150,0),realm.Channels[1]);
                                Assert.Equal(2,realm.Channels.Length);
                                Assert.Equal(new RealmMap(18,1,1),Assert.Single(realm.Maps));
                            }
                            Assert.Equal("Forbidden",(await Assert.ThrowsAsync<ControlException>(
                                () => reader.GetRealmAsync(0,limit.Token))).Code);
                            Assert.NotNull(frame.Host);
                            var collector = frame.GlobalServices.Single(s => s.Activity == ServiceActivity.LogEvents);
                            Assert.Equal(new LogStatistics(8, 2), frame.Samples[collector.Id].Log);
                            Assert.Equal(2, frame.GlobalServices.Count(s => s.Activity == ServiceActivity.Connections));
                            var sample = frame.Samples[worldId];
                            Assert.Equal(new WorldMapRegistration(1, 42, 17), Assert.Single(sample.RegisteredMaps!));
                        }
                    }
                    foreach (var reader in new[] { alice, bob })
                        while (reader.ReadMonitoring() is not { Source: MonitoringSource.Live } remaining ||
                               remaining.Services.ContainsKey(mapId) || remaining.GlobalServices.Any() ||
                               remaining.Services.ContainsKey(Proto.MakeSvrId(2, Proto.SVRGRP_WORLDSVR, 1)))
                            await Task.Delay(50, limit.Token);
                }
                Assert.Null(await accounts.Authenticate("Bob", Password, ct, bobCode));
                var chrisGrant = await NativeLogin.AuthorizeAsync(http, server, "Chris", Password, "", ct,
                    _ => throw new InvalidOperationException("No factor enrolled"));
                // Shorten the client timer only. Token validation and rotation still use OpenIddict.
                var refreshHandler = new FailFirstRefresh(new HttpClientHandler
                {
                    AllowAutoRedirect = false,
                    ServerCertificateCustomValidationCallback = (_, cert, _, _) => certificate.Equals(cert)
                });
                var refreshClient = new HttpClient(refreshHandler);
                await using var chris = await AdminSessionV2.ConnectWithRenewal(server,
                    new(chrisGrant.Access, chrisGrant.Refresh, TimeSpan.FromSeconds(4)), refreshClient, o =>
                    {
                        o.WebSocketConfiguration = ws => ws.RemoteCertificateValidationCallback =
                            (_, cert, _, _) => certificate.Equals(cert);
                        o.HttpMessageHandlerFactory = _ => new HttpClientHandler
                        {
                            ServerCertificateCustomValidationCallback = (_, cert, _, _) => certificate.Equals(cert)
                        };
                    }, ct);
                // Check authorization before the deliberately short renewal timer interrupts this connection.
                var command = new SetAutoStartCommand(Guid.NewGuid(), Guid.NewGuid(), 8, true);
                Assert.Equal("Forbidden", (await Assert.ThrowsAsync<ControlException>(() => chris.SetAutoStartAsync(command, ct))).Code);
                Assert.DoesNotContain(AccessPolicy.Start, bob.Permissions);
                Assert.Equal("Forbidden", (await Assert.ThrowsAsync<ControlException>(() =>
                    bob.ControlServiceAsync(new(Guid.NewGuid(), Guid.NewGuid(), 42, "Start"), ct))).Code);
                Assert.Equal("Forbidden", (await Assert.ThrowsAsync<ControlException>(() => bob.GetAuditAsync(5, ct))).Code);
                Assert.NotEmpty((await alice.GetAuditAsync(5, ct)).Entries);
                Assert.Equal("AlreadyLoggedIn", (await Assert.ThrowsAsync<ControlException>(() => Connect(() => aliceGrant.Access))).Code);
                Assert.Equal(alice.State.Cursor.ServerEpoch, (await alice.ProbeAsync(ct)).ServerEpoch);
                Assert.Equal("Forbidden", (await Assert.ThrowsAsync<ControlException>(() => bob.GetPreVersionsAsync(null, ct))).Code);
                Assert.Equal("DependencyUnavailable", (await Assert.ThrowsAsync<ControlException>(() => alice.GetPreVersionsAsync(null, ct))).Code);
                Assert.Equal(new AutoStartSetting(true, 8), alice.State.AutoStart);
                Assert.Equal(OperationStates.Unknown, (await alice.GetOperationAsync(interrupted, ct)).State);
                while ((await alice.GetOperationAsync(fenced, ct)).State == OperationStates.Accepted) await Task.Delay(50, ct);
                Assert.Equal(OperationStates.Unknown, (await alice.GetOperationAsync(fenced, ct)).State);
                Assert.Equal("InvalidPlan", (await alice.GetOperationAsync(malformed, ct)).ReasonCode);
                Assert.Equal("InvalidPlan", (await Assert.ThrowsAsync<ControlException>(() =>
                    alice.GetServiceActionReportAsync(malformed, ct))).Code);
                Assert.Equal("PreviewRequired", (await alice.GetOperationAsync(queued, ct)).ReasonCode);
                Assert.Equal("TargetChanged", (await alice.GetOperationAsync(priorEpoch, ct)).ReasonCode);
                Assert.Equal("PlanExpired", (await alice.GetOperationAsync(expiredJob, ct)).ReasonCode);
                Assert.Equal("Forbidden", (await alice.GetOperationAsync(revoked, ct)).ReasonCode);
                Assert.Equal("InvalidRequest", (await Assert.ThrowsAsync<ControlException>(() =>
                    alice.SetAutoStartAsync(command with { Enabled = null }, ct))).Code);
                Assert.True(alice.SupportsServicePlans);
                await AgentDiagnosticsTests.Desktop(factory, node, registry, alice, bob, ct);
                Assert.Equal(aliceId, alice.OperatorId);
                Assert.Equal("PreviewRequired", (await Assert.ThrowsAsync<ControlException>(() =>
                    alice.SetAutoStartAsync(command, ct))).Code);
                Assert.Equal("Forbidden", (await Assert.ThrowsAsync<ControlException>(() =>
                    bob.PreviewServiceActionAsync(new(Guid.NewGuid(), mapId, "Stop"), ct))).Code);
                while (alice.ReadMonitoring().Source != MonitoringSource.Live || bob.ReadMonitoring().Source != MonitoringSource.Live)
                    await Task.Delay(50, ct);
                var firstPlan = await alice.PreviewServiceActionAsync(new(Guid.NewGuid(), 0, "AutoStart", true), ct);
                var otherPlan = await bob.PreviewServiceActionAsync(new(Guid.NewGuid(), 0, "AutoStart", false), ct);
                var submit = new ConfirmServiceAction(Guid.NewGuid(), command.OperationId, firstPlan.PlanId);
                Assert.Equal("PlanExpired", (await Assert.ThrowsAsync<ControlException>(() =>
                    bob.ExecuteServiceActionAsync(submit, ct))).Code);
                var results = await Task.WhenAll(alice.ExecuteServiceActionAsync(submit, ct),
                    bob.ExecuteServiceActionAsync(new(Guid.NewGuid(), Guid.NewGuid(), otherPlan.PlanId), ct));
                Assert.Equal("PlanConsumed", (await Assert.ThrowsAsync<ControlException>(() =>
                    alice.ExecuteServiceActionAsync(submit with { OperationId = Guid.NewGuid() }, ct))).Code);
                Assert.Single(results, r => r.State == OperationStates.Applied);
                Assert.Single(results, r => r.ReasonCode == "VersionConflict");
                // SQL run crosses the 30 s reservation. SQLite exercises resumption within it.
                var failures = sandbox == null ? 1 : 9;
                aliceLink.FailuresLeft = failures;
                aliceLink.Socket!.Abort();
                await aliceLink.Retrying.Task.WaitAsync(ct);
                Assert.False(alice.Completion.IsCompleted);
                Assert.Null(alice.LiveSnapshot);
                Assert.Equal(MonitoringSource.Offline, alice.ReadMonitoring().Source);
                alice.Signal(LinkEvent.NetworkDown);
                Assert.False(alice.ReadConnection().NetworkAvailable);
                if (sandbox == null) alice.RetryNow();
                while (alice.Generation < 2 || alice.ReadMonitoring().Source != MonitoringSource.Live)
                {
                    Assert.False(alice.Completion.IsCompleted);
                    await Task.Delay(50, ct);
                }
                Assert.Equal(failures + 2, aliceLink.Attempts);
                Assert.Equal(2, alice.Generation);
                Assert.Equal(2, alice.ReadMonitoring().Generation);
                var connection = alice.ReadConnection();
                Assert.Equal(1, connection.Interruptions);
                Assert.Contains(connection.Events, e => e.Kind == LinkEvent.Restored);
                if (sandbox != null) Assert.True(connection.TotalOutage >= TimeSpan.FromSeconds(30));
                else Assert.Contains(connection.Events, e => e.Kind == LinkEvent.Manual);
                alice.Signal(LinkEvent.NetworkChanged);
                Assert.True(alice.ReadConnection().NetworkAvailable);
                var previousProbe = alice.ReadConnection().Latencies.Last().At;
                alice.Signal(LinkEvent.Wake);
                while (alice.ReadConnection().Latencies.Last().At == previousProbe) await Task.Delay(20, ct);
                Assert.Equal(2, alice.Generation);
                Assert.Equal(results[0], await alice.GetOperationAsync(command.OperationId, ct));
                Assert.Equal(results[0], await alice.ExecuteServiceActionAsync(submit with { RequestId = Guid.NewGuid() }, ct));
                Assert.Equal("OperationConflict", (await Assert.ThrowsAsync<ControlException>(() =>
                    alice.ExecuteServiceActionAsync(submit with { PlanId = Guid.NewGuid() }, ct))).Code);
                Assert.Equal("NotFound", (await Assert.ThrowsAsync<ControlException>(() => bob.GetOperationAsync(command.OperationId, ct))).Code);
                while (alice.State.AutoStart.SettingsRevision != 9 || bob.State.AutoStart.SettingsRevision != 9)
                    await Task.Delay(50, ct);
                Assert.Equal("PreviewRequired", (await Assert.ThrowsAsync<ControlException>(() =>
                    alice.ControlServiceAsync(new(Guid.NewGuid(), Guid.NewGuid(), mapId, "Reconnect"), ct))).Code);
                var reconnect = new ServiceActionQuery(Guid.NewGuid(), mapId, "Reconnect");
                ServiceActionPlan stale;
                var scopedGrant = await SignIn("Scoped");
                var scopedLink = new TestLink();
                await using (var scoped = await Connect(() => scopedGrant.Access, scopedLink))
                await using (var original = await GamePeer.Connect(mailbox, 2, Proto.SVRGRP_MAPSVR, ct))
                {
                    await using var permitted = await GamePeer.Connect(mailbox, 1, Proto.SVRGRP_MAPSVR, ct);
                    var inScope = Proto.MakeSvrId(1, Proto.SVRGRP_MAPSVR, 1);
                    // Finish the deliberately shortened token cycle before checking server authorization.
                    // Otherwise the local stale-data guard can win the race with the permission check.
                    while (chris.Generation < 2 || chris.LiveSnapshot == null)
                    {
                        Assert.False(chris.Completion.IsCompleted);
                        await Task.Delay(50, ct);
                    }
                    foreach (var reader in new[] { alice, scoped, chris })
                        while (reader.LiveSnapshot == null || reader.ReadMonitoring() is not { Source: MonitoringSource.Live } frame ||
                            !frame.Services.ContainsKey(mapId) || !frame.Services.ContainsKey(inScope))
                            await Task.Delay(50, ct);
                    Assert.Null(alice.AllowedServiceGroups);
                    Assert.Equal(new byte[] { 1 }, scoped.AllowedServiceGroups);
                    Assert.False(scoped.SupportsAgentDiagnostics);
                    Assert.False(scoped.SupportsInstance);
                    Assert.False(scoped.SupportsInfrastructure);
                    Assert.Equal("InstanceUnavailable", (await Assert.ThrowsAsync<ControlException>(
                        () => scoped.GetInfrastructureAsync(ct))).Code);
                    Assert.Equal("InstanceUnavailable", (await Assert.ThrowsAsync<ControlException>(
                        () => scoped.GetInstanceAsync(ct))).Code);
                    Assert.Contains(AccessPolicy.Reconnect, scoped.Permissions);
                    Assert.Equal("Forbidden", (await Assert.ThrowsAsync<ControlException>(() =>
                        scoped.PreviewServiceActionAsync(reconnect with { RequestId = Guid.NewGuid() }, ct))).Code);
                    Assert.Equal("Forbidden", (await Assert.ThrowsAsync<ControlException>(() =>
                        scoped.PreviewServiceActionAsync(new(Guid.NewGuid(), 0, "AutoStart", true), ct))).Code);
                    Assert.Equal("Forbidden", (await Assert.ThrowsAsync<ControlException>(() =>
                        chris.PreviewServiceActionAsync(reconnect with { RequestId = Guid.NewGuid() }, ct))).Code);
                    var preview = await scoped.PreviewServiceActionAsync(new(Guid.NewGuid(), inScope, "Reconnect"), ct);
                    Assert.Equal(inScope, preview.ServiceId);
                    stale = await alice.PreviewServiceActionAsync(reconnect, ct);
                    scopedLink.FailuresLeft = 10;
                    scopedLink.Socket!.Abort();
                    await scopedLink.Retrying.Task.WaitAsync(ct);
                    await scoped.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3), ct);
                    Assert.Equal(SessionEnd.Disposed, await scoped.Completion);
                }
                await using (var replacement = await GamePeer.Connect(mailbox, 2, Proto.SVRGRP_MAPSVR, ct))
                {
                    // Disposing the scoped peer removes a topology entry and triggers a full snapshot.
                    // Let the client finish that reset before testing the host's stale-plan guard.
                    while (alice.ReadMonitoring() is not { Source: MonitoringSource.Live } current ||
                           current.Services.ContainsKey(Proto.MakeSvrId(1, Proto.SVRGRP_MAPSVR, 1)) ||
                           !current.Services.ContainsKey(mapId)) await Task.Delay(50, ct);
                    var changed = await alice.ExecuteServiceActionAsync(new(Guid.NewGuid(), Guid.NewGuid(), stale.PlanId), ct);
                    Assert.Equal("TargetChanged", changed.ReasonCode);
                    Assert.True(await mailbox.ExecuteAsync(s => s.State.FindService(mapId)!.Conn != null, ct));
                    var fresh = await alice.PreviewServiceActionAsync(reconnect with { RequestId = Guid.NewGuid() }, ct);
                    var service = new ConfirmServiceAction(Guid.NewGuid(), Guid.NewGuid(), fresh.PlanId);
                    drop.OperationId = service.OperationId;
                    var lost = await Record.ExceptionAsync(() => alice.ExecuteServiceActionAsync(service, ct));
                    Assert.NotNull(lost);
                    Assert.True(drop.Committed.Task.IsCompletedSuccessfully, lost.ToString());
                    Assert.Equal(OperationStates.Accepted, (await drop.Committed.Task).State);
                    while (alice.Generation < 3 || alice.ReadMonitoring().Source != MonitoringSource.Live)
                    {
                        Assert.False(alice.Completion.IsCompleted);
                        await Task.Delay(50, ct);
                    }
                    while ((await alice.GetOperationAsync(service.OperationId, ct)).State == OperationStates.Accepted)
                        await Task.Delay(30, ct);
                    var report = await alice.GetServiceActionReportAsync(service.OperationId, ct);
                    Assert.Equal(OperationStates.Applied, report.Result.State);
                    Assert.Equal("Disconnect", Assert.Single(report.Steps).Effect);
                    var step = Assert.Single(report.Plan.PlannedSteps);
                    Assert.NotEqual(Guid.Empty, step.StepId);
                    Assert.Equal(step.StepId, report.Steps[0].StepId);
                    var replay = await alice.GetServiceActionReportAsync(service.OperationId, ct);
                    Assert.Equal(step.StepId, Assert.Single(replay.Steps).StepId);
                    Assert.Equal(report.Result, await alice.ExecuteServiceActionAsync(
                        service with { RequestId = Guid.NewGuid() }, ct));
                    Assert.Equal("NotFound", (await Assert.ThrowsAsync<ControlException>(() =>
                        bob.GetServiceActionReportAsync(service.OperationId, ct))).Code);
                }
                // Peer disposal removes the temporary Map. A client resynchronizing its topology
                // rejects game queries locally before the server can check the role.
                foreach (var reader in new[] { alice, bob, chris })
                    while (reader.LiveSnapshot == null || reader.ReadMonitoring().Services.ContainsKey(mapId) ||
                           reader.ReadMonitoring().Source != MonitoringSource.Live)
                    {
                        Assert.False(reader.Completion.IsCompleted);
                        await Task.Delay(50, ct);
                    }
                Assert.Equal(alice.State.Cursor.ServerEpoch, (await chris.ProbeAsync(ct)).ServerEpoch);
                Assert.Equal(2, refreshHandler.Attempts);
                Assert.Equal(2, scopedLink.Attempts);
                var recovered = await alice.SendAnnouncementAsync(new(Guid.NewGuid(), gameInterrupted, oldPreview), ct);
                Assert.Equal("Unknown", recovered.State);
                Assert.Equal("AnnouncementInterrupted", recovered.ReasonCode);
                var danaId = await accounts.Provision("dana", 1, Password, ct);
                var danaGrant = await SignIn("Dana");
                Guid game;
                await using (var dana = await Connect(() => danaGrant.Access, binary: false))
                    game = await GameCommandTests.Run(app, alice, dana, danaId, bob, ct);
                await ManagedWorldScenario.Run(app.Services, alice, dir.FullName, ct);
                await VerifyHistory(alice, bob, chris, submit, ct);
                var previous = aliceGrant;
                aliceGrant = await BrowserLogin.RefreshAsync(http, server, previous, ct);
                Assert.True(previous.Refresh != aliceGrant.Refresh);
                await alice.CycleConnection(ct);
                Assert.Equal(4, alice.Generation);
                Assert.Equal("Partial", (await alice.GetGameOperationAsync(game, ct)).State);
                Assert.Equal(results[0], await alice.GetOperationAsync(command.OperationId, ct));
                if (seconds > 0) await Load(seconds, app, chris, accounts, SignIn, getter => Connect(getter), server, http, ct);
                await accounts.Disable("alice", ct);
                await Assert.ThrowsAsync<HttpRequestException>(() => BrowserLogin.RefreshAsync(http, server, aliceGrant, ct));
                var denied = await Assert.ThrowsAsync<ControlException>(() => alice.SetAutoStartAsync(command, ct));
                Assert.Contains(denied.Code, new[] { "Forbidden", "Disconnected" });
                await alice.Completion.WaitAsync(ct);
                Assert.Null(alice.LiveSnapshot);
                await using var db = await app.Services.GetRequiredService<IDbContextFactory<ControlDb>>().CreateDbContextAsync(ct);
                Assert.Equal(9, (await db.Settings.SingleAsync(ct)).Revision);
                Assert.Equal(13, await db.Receipts.CountAsync(r => r.OperatorId == aliceId &&
                    !r.Command.StartsWith("Announcement/"), ct));
                Assert.Empty(await db.Outbox.ToListAsync(ct));
                Assert.Empty(await db.Dispatches.ToListAsync(ct));
                Assert.Empty(await db.ServiceReservations.ToListAsync(ct));
                Assert.True(probes >= 2);
                foreach (var phase in new[] { "authorization", "execute", "handler", "writer", "sql", "audit", "mailbox.queue" })
                    output.WriteLine($"Peak {phase} = {phases[phase]:F1} ms");
                Assert.False(await db.Audit.AnyAsync(a => a.OperationId == malformed && a.Outcome == "Dispatching", ct));
                Assert.False(await db.Audit.AnyAsync(a => a.OperationId == fenced && a.Outcome == "Dispatching", ct));
                Assert.Equal(0, await db.Audit.CountAsync(a => a.OperationId == queued && a.Outcome == "Dispatching", ct));
                Assert.True(await db.Audit.AnyAsync(a => a.OperatorId == bobId && a.Outcome == "Forbidden", ct));
            }
            finally { await app.StopAsync(); }
        }
        finally
        {
            if (isolated != null)
            {
                await using var cleanup = new ControlDb(new DbContextOptionsBuilder<ControlDb>().UseSqlServer(isolated).Options);
                await cleanup.Database.EnsureDeletedAsync();
            }
            dir.Delete(true);
        }
    }

    private static async Task VerifyHistory(AdminSessionV2 alice, AdminSessionV2 bob, AdminSessionV2 chris,
        ConfirmServiceAction submit, CancellationToken ct)
    {
        Assert.True(alice.SupportsServiceHistory && alice.SupportsAuditSearch && bob.SupportsServiceHistory);
        var now = DateTimeOffset.UtcNow.AddSeconds(1);
        var query = new ServiceHistoryQuery(Guid.NewGuid(), now.AddHours(-1), now);
        var all = (await alice.ListMyServiceActionsAsync(query, ct)).Items;
        Assert.Equal(10, all.Length);
        Assert.Single(all, entry => entry.ReasonCode == "InvalidPlan");
        Assert.Equal(all.Length, all.DistinctBy(x => x.OperationId).Count());
        Assert.Equal(submit.OperationId, Assert.Single(all, x => x.TargetId == 0).OperationId);
        var map = Proto.MakeSvrId(8, Proto.SVRGRP_MAPSVR, 1);
        var member = Assert.Single((await alice.ListMyServiceActionsAsync(query with
            { ServiceId = map, States = ["Failed", "Unknown", "Partial"], Action = "Stop" }, ct)).Items);
        Assert.Equal(Proto.MakeSvrId(8, Proto.SVRGRP_WORLDSVR, 1), member.TargetId);
        Assert.Equal(map, member.MatchedServiceId);
        Assert.Equal("RestartNotPersisted", member.ReasonCode);
        Assert.Contains(all, x => x.OperationId == member.OperationId && x.MatchedServiceId == x.TargetId);
        Assert.NotEqual(submit.OperationId, Assert.Single((await bob.ListMyServiceActionsAsync(query, ct)).Items).OperationId);
        Assert.Equal("Forbidden", (await Assert.ThrowsAsync<ControlException>(() => chris.ListMyServiceActionsAsync(query, ct))).Code);
        var small = query with { Limit = 2 };
        var first = await alice.ListMyServiceActionsAsync(small, ct);
        Assert.NotNull(first.Continuation);
        var next = small with { Continuation = first.Continuation };
        Assert.Equal("InvalidCursor", (await Assert.ThrowsAsync<ControlException>(() => bob.ListMyServiceActionsAsync(next, ct))).Code);
        foreach (var invalid in new[] { next with { Action = "Stop" }, next with { UntilUtc = now.AddMinutes(1) },
            next with { Continuation = "!" + first.Continuation } })
            Assert.Equal("InvalidCursor", (await Assert.ThrowsAsync<ControlException>(() => alice.ListMyServiceActionsAsync(invalid, ct))).Code);
        var collected = first.Items.ToList();
        while (next.Continuation != null)
        {
            var part = await alice.ListMyServiceActionsAsync(next with { RequestId = Guid.NewGuid() }, ct);
            collected.AddRange(part.Items);
            Assert.True(collected.Count <= all.Length);
            next = next with { Continuation = part.Continuation };
        }
        Assert.Equal(all, collected);
        foreach (var invalid in new[] { query with { Limit = 101 }, query with { States = ["Other"] },
            query with { FromUtc = now.AddDays(-32) }, query with { UntilUtc = query.FromUtc } })
            Assert.Equal("InvalidRequest", (await Assert.ThrowsAsync<ControlException>(() => alice.ListMyServiceActionsAsync(invalid, ct))).Code);
        var audit = new AuditSearchQuery(Guid.NewGuid(), query.FromUtc, now, alice.OperatorId,
            submit.OperationId, "ExecuteServiceAction", Limit: 1);
        Assert.Equal("Forbidden", (await Assert.ThrowsAsync<ControlException>(() => bob.SearchAuditAsync(audit, ct))).Code);
        Assert.Equal("InvalidRequest", (await Assert.ThrowsAsync<ControlException>(() =>
            alice.SearchAuditAsync(audit with { OperatorId = null }, ct))).Code);
        var attempt = await alice.SearchAuditAsync(audit, ct);
        Assert.Equal("OperationConflict", Assert.Single(attempt.Items).Outcome);
        Assert.NotNull(attempt.Continuation);
        var calls = await alice.SearchAuditAsync(audit with { Continuation = attempt.Continuation }, ct);
        Assert.Equal("Handled", Assert.Single(calls.Items).Outcome);
        Assert.NotEqual(attempt.Items[0].EventId, calls.Items[0].EventId);
        var rejected = await alice.SearchAuditAsync(audit with { OperatorId = bob.OperatorId, Outcome = "PlanExpired" }, ct);
        Assert.Equal(submit.RequestId, Assert.Single(rejected.Items).RequestId);
        Assert.Empty((await alice.SearchAuditAsync(audit with { Action = "' OR 1=1 --" }, ct)).Items);
    }

    private async Task Load(int seconds, WebApplication app, AdminSessionV2 reader, Accounts accounts,
        Func<string, Task<BrowserLogin.Grant>> login, Func<Func<string>, Task<AdminSessionV2>> connect,
        Uri server, HttpClient http, CancellationToken token)
    {
        await app.Services.GetRequiredService<ControlMailbox>().ExecuteAsync(control =>
        {
            for (uint id = 1; id <= 200; id++)
                control.State.Services[id] = new ServiceInstance { Id = id, Name = $"simulated-{id}" };
            return true;
        }, token);
        var clients = new List<(AdminSessionV2 Client, Func<Task> Rotate)>();
        try
        {
            for (int i = 0; i < 20; i++)
            {
                string name = $"load-{i}";
                await accounts.Provision(name, 1, Password, token);
                var grant = await login(name);
                var client = await connect(() => grant.Access);
                clients.Add((client, async () =>
                {
                    grant = await BrowserLogin.RefreshAsync(http, server, grant, token);
                    await client.CycleConnection(token);
                }));
            }
            while (clients[0].Client.ReadMonitoring().Source != MonitoringSource.Live) await Task.Delay(50, token);
            var denied = reader.PreviewServiceActionAsync(new(Guid.NewGuid(), 1, "Start"), token);
            long count = 0;
            var histogram = new long[15001];
            var sw = Stopwatch.StartNew();
            var rotate = Stopwatch.StartNew();
            var reauthorize = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < seconds)
            {
                await Task.WhenAll(clients.Select(async pair =>
                {
                    long start = Stopwatch.GetTimestamp();
                    var state = await pair.Client.RefreshServicesAsync(token);
                    Assert.Equal(200, state.Services.Count);
                    var ms = (int)Math.Ceiling(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                    Interlocked.Increment(ref histogram[Math.Min(15000, ms)]);
                }));
                count += clients.Count;
                if (reauthorize.Elapsed > TimeSpan.FromHours(7))
                {
                    // Simulate fresh interactive sign-ins after a shift, before the absolute 8-hour deadline.
                    for (int i = 0; i < clients.Count; i++)
                    {
                        await clients[i].Client.DisposeAsync();
                        var grant = await login($"load-{i}");
                        var renewed = await connect(() => grant.Access);
                        clients[i] = (renewed, async () =>
                        {
                            grant = await BrowserLogin.RefreshAsync(http, server, grant, token);
                            await renewed.CycleConnection(token);
                        });
                    }
                    rotate.Restart();
                    reauthorize.Restart();
                }
                if (rotate.Elapsed > TimeSpan.FromMinutes(10))
                {
                    await Task.WhenAll(clients.Select(c => c.Rotate()));
                    rotate.Restart();
                }
                await Task.Delay(250, token);
            }
            Assert.Equal("Forbidden", (await Assert.ThrowsAsync<ControlException>(() => denied)).Code);
            await using var verify = await app.Services.GetRequiredService<IDbContextFactory<ControlDb>>().CreateDbContextAsync(token);
            var readerId = reader.OperatorId;
            Assert.False(await verify.Receipts.AnyAsync(r => r.OperatorId == readerId, token));
            long total = 0;
            int p95 = Array.FindIndex(histogram, n => (total += n) >= count * 0.95);
            output.WriteLine($"20 clients, 200 simulated services, {count} snapshots, p95 = {p95} ms, elapsed = {sw.Elapsed}");

            // Only the isolated, disposable SQL Server catalog is used for this opt-in benchmark.
            await verify.Database.ExecuteSqlRawAsync("""
                INSERT INTO Audit (Id,OccurredUtc,Action,Outcome)
                SELECT TOP (100000) NEWID(),SYSUTCDATETIME(),N'Synthetic',N'Handled'
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
                """, token);
            var until = DateTimeOffset.UtcNow;
            async Task<double> Search(AdminSessionV2 client)
            {
                var started = Stopwatch.GetTimestamp();
                var result = await client.SearchAuditAsync(new(Guid.NewGuid(), until.AddDays(-1), until), token);
                Assert.Equal(50, result.Items.Length);
                return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }
            await Task.WhenAll(clients.Select(c => Search(c.Client)));
            var times = new List<double>();
            for (int i = 0; i < 10; i++)
                times.AddRange(await Task.WhenAll(clients.Select(c => Search(c.Client))));
            times.Sort();
            var latency = times[(int)(times.Count * .95) - 1];
            output.WriteLine($"20 sessions, 100000 synthetic audit events, {times.Count} searches, p95 = {latency:F1} ms");
            Assert.True(latency < 1000, $"Audit p95 {latency:F1} ms");
        }
        finally { foreach (var pair in clients) await pair.Client.DisposeAsync(); }
    }
}
