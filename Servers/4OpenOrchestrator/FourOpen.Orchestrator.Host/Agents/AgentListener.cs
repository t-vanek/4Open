using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FourOpen.Agent.Contracts;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace FourOpen.Orchestrator.Host;

internal sealed record AgentEndpoint(AgentSessions[] Nodes, Guid Epoch)
{
    internal AgentEndpoint(AgentSessions sessions, Guid epoch) : this(new[] { sessions }, epoch) { }

    internal bool Approved(string pin) => Nodes.Count(n => n.Approved(pin)) == 1;
}

internal sealed class AgentHub(AgentEndpoint endpoint, ILogger<AgentHub> log) : Hub, IAgentHubV1
{
    public Task<AgentSession> Open(AgentHello hello)
    {
        var connection = Context;
        var cert = connection.GetHttpContext()?.Connection.ClientCertificate ?? throw new HubException("AgentDenied");
        var pin = cert.GetCertHashString(HashAlgorithmName.SHA256);
        var sessions = endpoint.Nodes.SingleOrDefault(s => s.NodeId == hello?.NodeId);
        if (sessions == null || connection.Items.ContainsKey("node") || !endpoint.Approved(pin))
            throw new HubException("AgentDenied");
        try
        {
            var session = sessions.Open(hello!, endpoint.Epoch, connection.ConnectionId, pin,
                cert.NotAfter.ToUniversalTime(), connection.Abort);
            connection.Items["node"] = sessions;
            return Task.FromResult(session);
        }
        catch (HubException)
        {
            log.LogWarning("Agent session denied for configured node {Node}", sessions.NodeName);
            throw;
        }
    }

    public Task Report(AgentFrame snapshot)
    {
        if (!Context.Items.TryGetValue("node", out var value) || value is not AgentSessions sessions)
            throw new HubException("AgentDenied");
        sessions.Report(Context.ConnectionId, snapshot);
        return Task.CompletedTask;
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        if (Context.Items.TryGetValue("node", out var value) && value is AgentSessions sessions)
            sessions.Close(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }
}

// Separate Kestrel pipeline so operator tokens, identity routes and the admin audit filter
// cannot be used on the certificate-only agent port (or vice versa).
internal sealed class AgentListener(AgentOptions options, Projection projection,
    IDbContextFactory<ControlDb> factory, ILogger<AgentListener> log, AgentFleet? fleet = null,
    AgentSessions? sessions = null, AgentProbes? probes = null, AgentControls? controls = null) : BackgroundService
{
    private readonly AgentRuntime[] _nodes = fleet?.Nodes ?? [new(options, sessions!, probes!)];
    internal static WebApplication Build(AgentEndpoint endpoint, IPAddress address, int port,
        X509Certificate2 server, X509Certificate2 root)
    {
        var builder = WebApplication.CreateSlimBuilder(Array.Empty<string>());
        builder.Configuration.Sources.Clear();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(k => k.Listen(address, port, listen => listen.UseHttps(tls =>
        {
            tls.ServerCertificate = server;
            tls.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
            tls.ClientCertificateValidation = (leaf, _, _) =>
            {
                if (!endpoint.Approved(leaf.GetCertHashString(HashAlgorithmName.SHA256))) return false;
                const string clientAuth = "1.3.6.1.5.5.7.3.2";
                if (!leaf.Extensions.OfType<X509EnhancedKeyUsageExtension>()
                    .Any(eku => eku.EnhancedKeyUsages.Cast<Oid>().Any(id => id.Value == clientAuth))) return false;
                using var chain = new X509Chain();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(root);
                chain.ChainPolicy.ApplicationPolicy.Add(new Oid(clientAuth));
                // Private offline CA. The local approval list is rechecked on open and every registry refresh.
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                chain.ChainPolicy.DisableCertificateDownloads = true;
                return chain.Build(leaf);
            };
        })));
        builder.Services.AddSingleton(endpoint);
        builder.Services.AddSignalR(o =>
        {
            // 256 GUID-bound JSON readings, including running process identities.
            o.MaximumReceiveMessageSize = 96 * 1024;
            o.ClientTimeoutInterval = TimeSpan.FromSeconds(15);
            o.HandshakeTimeout = TimeSpan.FromSeconds(5);
        });
        var app = builder.Build();
        app.MapHub<AgentHub>(AgentProtocol.Path, o =>
        {
            o.Transports = HttpTransportType.WebSockets;
            o.TransportSendTimeout = TimeSpan.FromSeconds(5);
        });
        return app;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var server = X509CertificateLoader.LoadPkcs12FromFile(options.ServerPfx, options.ServerPassword,
            X509KeyStorageFlags.EphemeralKeySet);
        using var root = X509CertificateLoader.LoadCertificateFromFile(options.ClientCa);
        await using var app = Build(new(_nodes.Select(n => n.Sessions).ToArray(), projection.ServerEpoch), IPAddress.Parse(options.Address), options.Port, server, root);
        await Refresh(stoppingToken);
        await app.StartAsync(stoppingToken);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var hub = app.Services.GetRequiredService<IHubContext<AgentHub>>();
        var dispatch = Task.WhenAll(_nodes.Select(n => n.Probes.Run(hub, factory, projection.ServerEpoch, log, lifetime.Token))
            .Concat(_nodes.Where(n => n.Options.EnableControl && controls != null)
                .Select(n => controls!.Run(n, hub, log, lifetime.Token))));
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(AgentProtocol.ReportMs));
            while (await timer.WaitForNextTickAsync(stoppingToken)) await Refresh(stoppingToken);
        }
        finally
        {
            lifetime.Cancel();
            foreach (var node in _nodes) node.Sessions.Update(null, false);
            try { await dispatch; }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            await app.StopAsync();
        }
    }

    private async Task Refresh(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await using var db = await factory.CreateDbContextAsync(timeout.Token);
            var bindings = await db.AgentBindings.AsNoTracking().Where(b => b.EnvironmentId == options.EnvironmentId)
                .ToDictionaryAsync(b => b.ServiceId, timeout.Token);
            var instances = await db.Instances.AsNoTracking().Include(i => i.Services.Where(s => s.Active))
                .Where(i => i.EnvironmentId == options.EnvironmentId && i.Revision > 0)
                .ToDictionaryAsync(i => i.PatchRoute, timeout.Token);
            var duplicated = bindings.Values.Where(b => b.Fingerprint != null).GroupBy(b => b.Fingerprint)
                .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
            foreach (var node in _nodes)
            {
                var row = bindings.GetValueOrDefault(node.Options.ServiceId);
                var instance = instances.GetValueOrDefault(node.Options.ServiceId);
                var assignments = instance?.Services.Select(s => new ServiceAssignment(s.Id,
                    AgentProtocol.Address(s.Group, (byte)s.Kind, s.ServerId)))
                    .OrderBy(a => a.Address != AgentProtocol.Patch).ThenBy(a => a.Address).ToArray();
                var registration = instance != null && assignments?.FirstOrDefault() is { Address: AgentProtocol.Patch } patch
                    ? new AgentRegistration(instance.NodeId, instance.EnvironmentId, instance.Revision, patch.Id) : null;
                node.Sessions.Update(row, registration != null && !duplicated.Contains(row?.Fingerprint), registration, assignments);
            }
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            foreach (var node in _nodes) node.Sessions.Update(null, false);
            log.LogWarning("Agent approval unavailable ({Reason}). Check --init-db and the control database.", ex.GetType().Name);
        }
    }
}
