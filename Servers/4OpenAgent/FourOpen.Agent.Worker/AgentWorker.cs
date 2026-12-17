using System.Diagnostics;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FourOpen.Agent.Contracts;
using FourOpen.Containers;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FourOpen.Agent.Worker;

internal sealed class PatchMonitor : IDisposable
{
    private readonly HttpClient _client;
    public PatchMonitor() : this(ContainerWire.ObserverPath) { }
    internal PatchMonitor(string socket) => _client = ContainerWire.Connect(socket);

    public Task<ServiceReading> Read(CancellationToken token) => Read(AgentProtocol.Patch, token);

    // One deadline for the entire report. A failed observer call affects only its own service.
    internal async Task<ServiceReading[]> Collect(AgentSession session, CancellationToken token)
    {
        if (session.Assignments is not { } assignments) return [await Read(token)];
        if (assignments.Length is 0 or > AgentProtocol.MaxServices || session.Registration == null ||
            assignments.Any(a => a == null || a.Id == Guid.Empty || ContainerWire.ObserverService(a.Address) == null) ||
            assignments.DistinctBy(a => a.Id).Count() != assignments.Length ||
            assignments.DistinctBy(a => a.Address).Count() != assignments.Length ||
            !assignments.Any(a => a.Address == AgentProtocol.Patch && a.Id == session.Registration.PatchId))
            throw new InvalidDataException("Invalid service assignment.");
        var result = assignments.Select(a => new ServiceReading(a.Address, ObservedState.Unknown, null, 0)
            { RegisteredId = a.Id }).ToArray();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMilliseconds(1500));
        var start = Stopwatch.GetTimestamp();
        try
        {
            await Parallel.ForEachAsync(Enumerable.Range(0, result.Length),
                new ParallelOptions { CancellationToken = limit.Token, MaxDegreeOfParallelism = 8 }, async (i, ct) =>
                {
                    var item = assignments[i];
                    var sample = await Read(item.Address, ct);
                    result[i] = sample with { RegisteredId = item.Id };
                });
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && limit.IsCancellationRequested) { }
        token.ThrowIfCancellationRequested();
        var age = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        return result.Select(r => age >= AgentProtocol.FreshMs
            ? r with { State = ObservedState.Unknown, InstanceIdentity = null, SampleAgeMs = 0 }
            : r with { SampleAgeMs = (int)age }).ToArray();
    }

    internal async Task<ServiceReading> Read(uint address, CancellationToken token)
    {
        var start = Stopwatch.GetTimestamp();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMilliseconds(1500));
        try
        {
            var path = address == AgentProtocol.Patch ? "patchsvr" : FormattableString.Invariant($"observe/{address}");
            var state = await _client.GetFromJsonAsync<ContainerState>(path, limit.Token);
            if (state != null && state.Identity != Guid.Empty)
                return new(address, state.Running ? ObservedState.Running : ObservedState.Stopped,
                    state.Identity, (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or System.Text.Json.JsonException
            or OperationCanceledException && !token.IsCancellationRequested) { }
        return new(address, ObservedState.Unknown, null, 0);
    }

    public void Dispose() => _client.Dispose();
}

internal sealed class AgentWorker(IConfiguration config, PatchMonitor monitor, ILogger<AgentWorker> log) : BackgroundService
{
    internal string ControlSocket { get; init; } = ContainerWire.SocketPath;

    private static void ValidateEndpoint(Uri endpoint, bool deployment = false)
    {
        if (endpoint.Scheme != "https" || endpoint.AbsolutePath != (deployment ? "/agents/v2" : AgentProtocol.Path) ||
            endpoint.UserInfo != "" || endpoint.Query != "" || endpoint.Fragment != "")
            throw new InvalidOperationException("Agent:Endpoint requires HTTPS and the configured agent protocol path.");
    }

    internal static HubConnection Connect(Uri endpoint, X509Certificate2 certificate, X509Certificate2? serverCa = null, bool deployment = false)
    {
        ValidateEndpoint(endpoint, deployment);
        return new HubConnectionBuilder().WithUrl(endpoint, options =>
        {
            options.SkipNegotiation = true;
            options.Transports = HttpTransportType.WebSockets;
            options.ClientCertificates = new X509CertificateCollection { certificate };
            if (serverCa != null)
                options.WebSocketConfiguration = socket =>
                    socket.RemoteCertificateValidationCallback = (_, peer, _, errors) =>
                    {
                        if (peer is not X509Certificate2 leaf ||
                            (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0) return false;
                        using var chain = new X509Chain();
                        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                        chain.ChainPolicy.CustomTrustStore.Add(serverCa);
                        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                        chain.ChainPolicy.DisableCertificateDownloads = true;
                        chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
                        return chain.Build(leaf);
                    };
        }).Build();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        string Required(string name) => config["Agent:" + name] is { Length: > 0 } value ? value :
            throw new InvalidOperationException($"Configure Agent:{name}.");
        var endpoint = new Uri(Required("Endpoint"), UriKind.Absolute);
        ValidateEndpoint(endpoint);
        var hello = new AgentHello(AgentProtocol.Version, Required("EnvironmentId"), Guid.Parse(Required("NodeId")),
            Guid.NewGuid(), typeof(AgentWorker).Assembly.GetName().Version!.ToString(3)) { SupportsRegistration = true, SupportsInventory = true };
        if (hello.NodeId == Guid.Empty) throw new InvalidOperationException("Invalid agent identity.");
        var certificatePath = Required("CertificateFile");
        PatchJournal? journal = null;
        var directory = config["Agent:JournalDirectory"];
        var enabled = config.GetValue("Agent:EnableControl", false);
        if (enabled && string.IsNullOrEmpty(directory)) throw new InvalidOperationException("Process control requires a journal.");
        using var helper = enabled ? ContainerWire.Connect(ControlSocket) : null;
        var control = helper == null ? null : new ProcessControl(monitor, helper, TimeProvider.System);
        var infrastructure = config.GetValue("Agent:ReportInfrastructure", true)
            ? new InfrastructureMonitor(directory) : null;
        bool TryOpenJournal(bool initial)
        {
            if (journal != null || string.IsNullOrEmpty(directory)) return false;
            try
            {
                journal = new(directory, hello.EnvironmentId, hello.NodeId, TimeProvider.System, createIfMissing: initial);
                hello = hello with { JournalId = journal.Id, SupportsProcessControl = enabled };
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException
                or InvalidDataException or ArgumentException or InvalidOperationException)
            {
                if (initial) log.LogWarning("Journal unavailable ({Reason}). Monitoring continues while waiting for the original volume.", ex.GetType().Name);
                return false;
            }
        }
        TryOpenJournal(true);
        int delay = 1;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Reload on every handshake. Never fall back to a previously approved certificate.
                using var cert = X509CertificateLoader.LoadPkcs12FromFile(certificatePath,
                    config["Agent:CertificatePassword"], X509KeyStorageFlags.EphemeralKeySet);
                if (!cert.HasPrivateKey) throw new InvalidOperationException("Missing agent private key.");
                using var serverCa = config["Agent:ServerCa"] is { Length: > 0 } file ?
                    X509CertificateLoader.LoadCertificateFromFile(file) : null;
                await using var hub = Connect(endpoint, cert, serverCa);
                using var opening = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                opening.CancelAfter(TimeSpan.FromSeconds(10));
                await hub.StartAsync(opening.Token);
                var session = await hub.InvokeAsync<AgentSession>(nameof(IAgentHubV1.Open), hello, opening.Token);
                if (session.SessionId == Guid.Empty || session.ReportEveryMs != AgentProtocol.ReportMs ||
                    session.ExpiresAfterMs != AgentProtocol.ExpiresMs ||
                    session.Registration?.Matches(hello) == false) throw new InvalidDataException("Invalid agent session.");
                if (journal != null)
                {
                    if (control != null && session.AllowProcessControl)
                    {
                        hub.On<ProcessRequest, ProcessReply>(nameof(IAgentProcessControl.ExecuteProcess),
                            request => journal.Control(session, request, control.Execute, stoppingToken));
                        hub.On<ProcessRequest, ProcessReply>(nameof(IAgentProcessControl.ReadProcessResult),
                            request => journal.Control(session, request, null, stoppingToken));
                    }
                    hub.On<StepRequest, StepReply>(nameof(IPatchObserver.ObservePatch),
                        request => journal.Handle(session, request, monitor.Read, stoppingToken));
                    hub.On<StepRequest, StepReply>(nameof(IPatchObserver.ReadStep),
                        request => journal.Handle(session, request, null, stoppingToken));
                }
                log.LogInformation("Monitoring {Count} services on instance {NodeId}", session.Assignments?.Length ?? 1, hello.NodeId);
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(session.ReportEveryMs));
                long sequence = 0;
                do
                {
                    var health = journal?.Health() ?? (string.IsNullOrEmpty(directory)
                        ? JournalHealth.Disabled : JournalHealth.Unavailable);
                    if (session.AcceptInfrastructure) infrastructure?.StartPoll();
                    var readings = await monitor.Collect(session, stoppingToken);
                    var frame = new AgentFrame(session.SessionId, session.BindingRevision, ++sequence, readings)
                    {
                        Journal = health, Registration = session.Registration,
                        Infrastructure = session.AcceptInfrastructure ? infrastructure?.Latest() : null
                    };
                    using var send = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    send.CancelAfter(TimeSpan.FromSeconds(3));
                    await hub.InvokeAsync(nameof(IAgentHubV1.Report), frame, send.Token);
                    delay = 1;
                    if (sequence % 5 == 0 && TryOpenJournal(false))
                    {
                        log.LogInformation("Journal restored. Opening a new session to verify its identity.");
                        break;
                    }
                } while (await timer.WaitForNextTickAsync(stoppingToken));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                log.LogWarning("Agent connection ended ({Reason}), retrying in {Seconds}s", ex.GetType().Name, delay);
            }
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(30000, delay * Random.Shared.Next(850, 1151))), stoppingToken);
            delay = Math.Min(30, delay * 2);
        }
    }
}
