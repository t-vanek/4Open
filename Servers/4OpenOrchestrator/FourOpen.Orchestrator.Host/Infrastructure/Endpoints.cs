using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FourOpen.Communication;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.AspNetCore.SignalR;

namespace FourOpen.Orchestrator.Host.Infrastructure;

internal sealed class DeploymentAccess(Accounts accounts, AccessPolicy policy, IConfiguration config)
{
    internal async Task<bool> Allowed(Operator op, bool automation, CancellationToken token) =>
        op.Role == 1 && policy.CanReadAgent(op) && policy.Can(op, AccessPolicy.AgentControl) &&
        policy.CanService(op, "Restart") && policy.Can(op, AccessPolicy.Audit) &&
        policy.ServiceGroups(op) == null && config[$"AgentAccess:Roles:{op.Role}"] == null &&
        config[$"AgentAccess:Operators:{op.Id:D}"] == null &&
        (!automation || policy.Can(op, AccessPolicy.AgentAutomation)) && await accounts.IsCurrent(op, token);
}

internal sealed class DeploymentHub(Fleet fleet, DeploymentAccess access) : Hub, IDeploymentHub
{
    private string Peer()
    {
        var cert = Context.GetHttpContext()?.Connection.ClientCertificate;
        if (cert == null || DateTime.UtcNow >= cert.NotAfter.ToUniversalTime()) throw new HubException("AgentDenied");
        return cert.GetCertHashString(HashAlgorithmName.SHA256);
    }

    public Task<Session> Open(Handshake hello) => Task.FromResult(fleet.Open(hello, Context.ConnectionId, Peer()));

    public Task<Work?> Report(Inventory frame)
    {
        Peer();
        return fleet.Report(Context.ConnectionId, frame,
            (op, automatic) => access.Allowed(op, automatic, Context.ConnectionAborted));
    }

    public Task Complete(StepResult result)
    {
        Peer();
        fleet.Complete(Context.ConnectionId, result);
        return Task.CompletedTask;
    }

    public override Task OnDisconnectedAsync(Exception? error)
    {
        fleet.Close(Context.ConnectionId);
        return base.OnDisconnectedAsync(error);
    }
}

internal sealed class DeploymentListener(Fleet fleet, DeploymentAccess access, IConfiguration config) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = config.GetSection("Infrastructure");
        using var server = X509CertificateLoader.LoadPkcs12FromFile(options["ServerPfx"]!, options["ServerPassword"],
            X509KeyStorageFlags.EphemeralKeySet);
        using var root = X509CertificateLoader.LoadCertificateFromFile(options["ClientCa"]!);
        var b = WebApplication.CreateSlimBuilder([]);
        b.Configuration.Sources.Clear();
        b.Logging.SetMinimumLevel(LogLevel.Warning);
        b.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Parse(options["Address"] ?? "0.0.0.0"),
            options.GetValue("Port", 9443), listen => listen.UseHttps(tls =>
        {
            tls.ServerCertificate = server;
            tls.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
            tls.ClientCertificateValidation = (leaf, _, _) =>
            {
                const string usage = "1.3.6.1.5.5.7.3.2";
                if (!fleet.Approved(leaf.GetCertHashString(HashAlgorithmName.SHA256)) ||
                    !leaf.Extensions.OfType<X509EnhancedKeyUsageExtension>()
                        .Any(e => e.EnhancedKeyUsages.Cast<Oid>().Any(id => id.Value == usage))) return false;
                using var chain = new X509Chain();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(root);
                chain.ChainPolicy.ApplicationPolicy.Add(new Oid(usage));
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                chain.ChainPolicy.DisableCertificateDownloads = true;
                return chain.Build(leaf);
            };
        })));
        b.Services.AddSingleton(fleet);
        b.Services.AddSingleton(access);
        b.Services.AddSignalR(o => o.MaximumReceiveMessageSize = 256 * 1024);
        await using var app = b.Build();
        app.MapHub<DeploymentHub>("/agents/v2", o => o.Transports = HttpTransportType.WebSockets);
        await app.StartAsync(stoppingToken);
        await app.WaitForShutdownAsync(stoppingToken);
    }
}

internal static class Endpoints
{
    internal static void Register(IServiceCollection services, IConfiguration config)
    {
        if (config.GetValue<bool>("Control:DockerControl") || config.GetValue<bool>("Agents:Enabled") ||
            !config.GetValue<bool>("Identity:RequireMfa"))
            throw new InvalidOperationException("Disable legacy control and require MFA.");
        services.AddSingleton(sp =>
        {
            var section = config.GetSection("Infrastructure");
            return new Fleet(section["Directory"] ?? throw new InvalidDataException("Missing directory"),
                Catalog.Load(section["Catalog"]!), section.GetSection("Nodes").Get<Dictionary<string,string>>() ?? [],
                sp.GetRequiredService<TimeProvider>(), section["RevokedPinsFile"]);
        });
        services.AddSingleton<DeploymentAccess>();
        services.AddHostedService<DeploymentListener>();
    }

    internal static void Map(WebApplication app)
    {
        var group = app.MapGroup("/infrastructure/v1").RequireAuthorization();
        group.AddEndpointFilter(async (ctx, next) =>
        {
            var http = ctx.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            if (Accounts.Validate(http.User) is not { } op || !await http.RequestServices.GetRequiredService<DeploymentAccess>()
                .Allowed(op, false, http.RequestAborted)) return Results.Forbid();
            http.Items["operator"] = op;
            try { return await next(ctx); }
            catch (InvalidDataException ex) { return Results.Conflict(new { error = ex.Message }); }
            catch (YamlDotNet.Core.YamlException ex)
            {
                return Results.BadRequest(new { error = $"Invalid YAML at line {ex.Start.Line}, column {ex.Start.Column}. Check keys, indentation and value types." });
            }
        });
        static Operator Actor(HttpContext http) => (Operator)http.Items["operator"]!;
        group.MapGet("/status", (Fleet f) => f.Status());
        group.MapGet("/operations/{id:guid}", (Fleet f, Guid id) =>
            f.Operation(id) is { } operation ? Results.Ok(operation) : Results.NotFound());
        group.MapGet("/history", (Fleet f) => f.History());
        group.MapGet("/draft", (Fleet f, long? revision) => Results.Text(f.Export(revision, edit: true), "application/yaml"));
        group.MapGet("/export", (Fleet f, long? revision) => Results.Text(f.Export(revision), "application/yaml"));
        group.MapPost("/maintenance/{phase}", (Fleet f, HttpContext h, string phase) =>
            f.Plan(Actor(h), f.Export(null, true), transition: phase));
        group.MapPost("/preview", (Fleet f, HttpContext h, Proposal p) =>
            f.Plan(Actor(h), p.Yaml, p.Restart));
        group.MapPost("/confirm/{hash}", (Fleet f, HttpContext h, string hash, AccessPolicy policy) =>
            new { OperationId = f.Apply(Actor(h), hash, policy.Can(Actor(h), AccessPolicy.AgentAutomation)) });
        group.MapPost("/acknowledge/{id:guid}", (Fleet f, HttpContext h, Guid id) =>
            f.Acknowledge(Actor(h), id));
    }

    internal sealed record Proposal(string Yaml, string? Restart);
}
