using Microsoft.Data.SqlClient;
using OtpNet;
using TControl.Server.Control;
using System.Diagnostics;
using Xunit.Abstractions;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using FourOpen.Admin.Client;
using FourOpen.Admin.Client.Discovery;
using FourOpen.Control.Contracts.V2;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace TControl.Host.Tests;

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

    private async Task Exercise(string? sandbox)
    {
        int seconds = sandbox == null ? 0 : int.Parse(Environment.GetEnvironmentVariable("TCONTROL_LOAD_SECONDS") ?? "0");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(180 + seconds));
        var ct = timeout.Token;
        var dir = Directory.CreateTempSubdirectory("control-v2-");
        string? isolated = sandbox == null ? null : new SqlConnectionStringBuilder(sandbox)
            { InitialCatalog = "TControlTest_" + Guid.NewGuid().ToString("N") }.ConnectionString;
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Development", ContentRootPath = dir.FullName, ApplicationName = typeof(ControlHost).Assembly.GetName().Name
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Identity:KeyDirectory"] = Path.Combine(dir.FullName, "keys"),
            ["Permissions:4"] = "services.read,services.autostart.write,operations.read.own",
            ["ConnectionStrings:ControlState"] = isolated,
            ["ConnectionStrings:LocalState"] = $"Data Source={dir.FullName}/state.db;Pooling=False",
            ["Control:ProcessStateDirectory"] = Path.Combine(dir.FullName, "processes")
        });
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.UseHttps(certificate)));
        try
        {
            await using var app = ControlHost.Build(builder);
            await ControlHost.Prepare(app.Services, true);
            await ControlHost.Prepare(app.Services, true);
            int probes = 0;
            using var meter = new System.Diagnostics.Metrics.MeterListener();
            meter.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == ControlTelemetry.Name && instrument.Name == "tcontrol.requests")
                    listener.EnableMeasurementEvents(instrument);
            };
            meter.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                foreach (var tag in tags)
                    if (tag.Key == "method" && tag.Value is "Probe") Interlocked.Add(ref probes, (int)value);
            });
            meter.Start();
            var accounts = app.Services.GetRequiredService<Accounts>();
            var aliceId = await accounts.Provision("alice", 1, Password, ct);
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
            Assert.Null(await accounts.Authenticate("alice' --", Password, ct));
            Assert.Null(await accounts.Authenticate("alice", "wrong' --", ct));
            // Simulate a crash after a durable commit but before the notification, and a pending external effect.
            var interrupted = Guid.NewGuid();
            var fenced = Guid.NewGuid();
            var queued = Guid.NewGuid();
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
                Assert.DoesNotContain(secret, (await pending.Factors.SingleAsync(f => f.OperatorId == bobId, ct)).ProtectedKey);
                await pending.SaveChangesAsync(ct);
            }
            await ControlHost.Prepare(app.Services, false);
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
                ClientWebSocket? aliceSocket = null;
                Task<AdminSessionV2> Connect(Func<string> accessToken, bool simulateFailure = false, bool binary = true) => AdminSessionV2.ConnectAsync(server,
                    () => Task.FromResult<string?>(accessToken()), o =>
                    {
                        if (simulateFailure)
                        {
                            o.WebSocketFactory = async (context, cancellation) =>
                            {
                                var socket = new ClientWebSocket();
                                socket.Options.RemoteCertificateValidationCallback = (_, cert, _, _) => certificate.Equals(cert);
                                socket.Options.SetRequestHeader("Authorization", "Bearer " + accessToken());
                                await socket.ConnectAsync(new UriBuilder(context.Uri) { Scheme = "wss" }.Uri, cancellation);
                                aliceSocket = socket;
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
                await using var alice = await Connect(() => aliceGrant.Access, simulateFailure: true);
                var prompts = 0;
                var bobGrant = await NativeLogin.AuthorizeAsync(http, discovered.Server.Issuer, "Bob", Password, "", ct,
                    _ => { prompts++; return Task.FromResult(bobCode = totp.ComputeTotp()); });
                Assert.Equal(1, prompts);
                await using var bob = await Connect(() => bobGrant.Access, binary: false);
                Assert.Null(await accounts.Authenticate("Bob", Password, ct, bobCode));
                var chrisGrant = await NativeLogin.AuthorizeAsync(http, server, "Chris", Password, "", ct,
                    _ => throw new InvalidOperationException("No factor enrolled"));
                // Shorten the client timer only. Token validation and rotation still use OpenIddict.
                var refreshClient = new HttpClient(new HttpClientHandler
                {
                    AllowAutoRedirect = false,
                    ServerCertificateCustomValidationCallback = (_, cert, _, _) => certificate.Equals(cert)
                });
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
                Assert.Equal(OperationStates.Failed, (await alice.GetOperationAsync(queued, ct)).State);
                var command = new SetAutoStartCommand(Guid.NewGuid(), Guid.NewGuid(), 8, true);
                Assert.Equal("Forbidden", (await Assert.ThrowsAsync<ControlException>(() => chris.SetAutoStartAsync(command, ct))).Code);
                Assert.Equal("InvalidRequest", (await Assert.ThrowsAsync<ControlException>(() =>
                    alice.SetAutoStartAsync(command with { Enabled = null }, ct))).Code);
                var competing = new SetAutoStartCommand(Guid.NewGuid(), Guid.NewGuid(), 8, false);
                var results = await Task.WhenAll(alice.SetAutoStartAsync(command, ct), bob.SetAutoStartAsync(competing, ct));
                Assert.Single(results, r => r.State == OperationStates.Applied);
                Assert.Single(results, r => r.ReasonCode == "VersionConflict");
                aliceSocket!.Abort();
                while (alice.Generation < 2 || alice.LiveSnapshot == null) await Task.Delay(50, ct);
                Assert.Equal(2, alice.Generation);
                Assert.Equal(results[0], await alice.GetOperationAsync(command.OperationId, ct));
                Assert.Equal(results[0], await alice.SetAutoStartAsync(command with { RequestId = Guid.NewGuid() }, ct));
                Assert.Equal("OperationConflict", (await Assert.ThrowsAsync<ControlException>(() =>
                    alice.SetAutoStartAsync(command with { Enabled = false }, ct))).Code);
                Assert.Equal("NotFound", (await Assert.ThrowsAsync<ControlException>(() => bob.GetOperationAsync(command.OperationId, ct))).Code);
                while (alice.State.AutoStart.SettingsRevision != 9 || bob.State.AutoStart.SettingsRevision != 9)
                    await Task.Delay(50, ct);
                var service = new ServiceCommand(Guid.NewGuid(), Guid.NewGuid(), 42, "Start");
                Assert.Equal(OperationStates.Accepted, (await alice.ControlServiceAsync(service, ct)).State);
                while ((await alice.GetOperationAsync(service.OperationId, ct)).State == OperationStates.Accepted)
                    await Task.Delay(30, ct);
                Assert.Equal(OperationStates.Failed, (await alice.GetOperationAsync(service.OperationId, ct)).State);
                while (chris.Generation < 2 || chris.LiveSnapshot == null)
                {
                    Assert.False(chris.Completion.IsCompleted);
                    await Task.Delay(50, ct);
                }
                Assert.Equal(alice.State.Cursor.ServerEpoch, (await chris.ProbeAsync(ct)).ServerEpoch);
                var recovered = await alice.SendAnnouncementAsync(new(Guid.NewGuid(), gameInterrupted, oldPreview), ct);
                Assert.Equal("Unknown", recovered.State);
                Assert.Equal("AnnouncementInterrupted", recovered.ReasonCode);
                var danaId = await accounts.Provision("dana", 1, Password, ct);
                var danaGrant = await SignIn("Dana");
                Guid game;
                await using (var dana = await Connect(() => danaGrant.Access, binary: false))
                    game = await GameCommandTests.Run(app, alice, dana, danaId, bob, ct);
                var previous = aliceGrant;
                aliceGrant = await BrowserLogin.RefreshAsync(http, server, previous, ct);
                Assert.True(previous.Refresh != aliceGrant.Refresh);
                await alice.CycleConnection(ct);
                Assert.Equal(3, alice.Generation);
                Assert.Equal("Partial", (await alice.GetGameOperationAsync(game, ct)).State);
                Assert.Equal(results[0], await alice.GetOperationAsync(command.OperationId, ct));
                if (seconds > 0) await Load(seconds, app, accounts, SignIn, getter => Connect(getter), server, http, ct);
                await accounts.Disable("alice", ct);
                await Assert.ThrowsAsync<HttpRequestException>(() => BrowserLogin.RefreshAsync(http, server, aliceGrant, ct));
                var denied = await Assert.ThrowsAsync<ControlException>(() => alice.SetAutoStartAsync(command, ct));
                Assert.Contains(denied.Code, new[] { "Forbidden", "Disconnected" });
                await alice.Completion.WaitAsync(ct);
                Assert.Null(alice.LiveSnapshot);
                await using var db = await app.Services.GetRequiredService<IDbContextFactory<ControlDb>>().CreateDbContextAsync(ct);
                Assert.Equal(9, (await db.Settings.SingleAsync(ct)).Revision);
                Assert.Equal(5, await db.Receipts.CountAsync(r => r.OperatorId == aliceId &&
                    !r.Command.StartsWith("Announcement/"), ct));
                Assert.Empty(await db.Outbox.ToListAsync(ct));
                Assert.Empty(await db.Dispatches.ToListAsync(ct));
                Assert.True(probes >= 2);
                Assert.False(await db.Audit.AnyAsync(a => a.OperationId == fenced && a.Outcome == "Dispatching", ct));
                Assert.Equal(1, await db.Audit.CountAsync(a => a.OperationId == queued && a.Outcome == "Dispatching", ct));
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

    private async Task Load(int seconds, WebApplication app, Accounts accounts,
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
                await accounts.Provision(name, 7, Password, token);
                var grant = await login(name);
                var client = await connect(() => grant.Access);
                clients.Add((client, async () =>
                {
                    grant = await BrowserLogin.RefreshAsync(http, server, grant, token);
                    await client.CycleConnection(token);
                }));
            }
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
            long total = 0;
            int p95 = Array.FindIndex(histogram, n => (total += n) >= count * 0.95);
            output.WriteLine($"20 clients, 200 simulated services, {count} snapshots, p95 = {p95} ms, elapsed = {sw.Elapsed}");
        }
        finally { foreach (var pair in clients) await pair.Client.DisposeAsync(); }
    }
}
