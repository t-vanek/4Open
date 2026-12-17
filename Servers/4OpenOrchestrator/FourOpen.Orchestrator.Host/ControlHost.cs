global using FourOpen.Orchestrator.Contracts.V2;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;
using FourOpen.Orchestrator.Core;
using FourOpen.Orchestrator.Core.Control;
using FourOpen.Orchestrator.Core.Ops;
using Wolverine;
using System.Security.Cryptography.X509Certificates;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using OpenTelemetry.Resources;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.DataProtection;

namespace FourOpen.Orchestrator.Host;

public static class ControlHost
{
    public static async Task Main(string[] args)
    {
        Guid? node = null;
        if (args is ["--agent-node", var nodeText, var command, ..] &&
            command is "--approve-agent" or "--rotate-agent" or "--revoke-agent" or "--probe-agent" or "--agent-result" &&
            Guid.TryParse(nodeText, out var nodeId) && nodeId != Guid.Empty)
        {
            node = nodeId;
            args = args[2..];
        }
        else if (args.Contains("--agent-node")) throw new ArgumentException("Expected --agent-node NODE_ID followed by an agent command.");

        AgentRuntime? Selected(IServiceProvider provider)
        {
            if (provider.GetService<AgentFleet>() is { } fleet) return fleet.Require(node);
            if (node != null && provider.GetService<AgentOptions>()?.NodeId != node)
                throw new InvalidOperationException("Unknown node.");
            return null;
        }

        if (args.Contains("--export-profile"))
        {
            if (args is not ["--export-profile", var name] || string.IsNullOrWhiteSpace(name) ||
                name.Length > 60 || name != name.Trim() || name.Any(char.IsControl))
                throw new ArgumentException("Expected --export-profile NAME.");
            var config = WebApplication.CreateBuilder(Array.Empty<string>()).Configuration;
            if (!Uri.TryCreate(config["Identity:Issuer"], UriKind.Absolute, out var issuer) ||
                issuer.Scheme != "https" || issuer.Port == 0 || !issuer.IsWellFormedOriginalString() ||
                issuer.UserInfo != "" || issuer.AbsolutePath != "/" || issuer.Query != "" || issuer.Fragment != "")
                throw new InvalidOperationException("Set Identity:Issuer to the public HTTPS origin of 4OpenOrchestrator.");
            object profile = new { Name = name, Issuers = new[] { issuer.AbsoluteUri } };
            if (config.GetValue<bool>("Agents:Enabled") &&
                config.GetSection("Agents").Get<AgentOptions>(o => o.ErrorOnUnknownConfiguration = true) is { Nodes.Length: > 0 } options)
            {
                options.Validate();
                var instances = new AgentFleet(options, TimeProvider.System).Nodes.Select(n => n.Choice).ToArray();
                profile = new { Name = name, Issuers = new[] { issuer.AbsoluteUri }, Instances = instances };
            }
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { Profiles = new[] { profile } }));
            return;
        }
        if (args.Any(a => a is "--list-reservations" or "--release-reservation" or "--release-agent-reservation"))
        {
            await using var admin = Build(WebApplication.CreateBuilder(Array.Empty<string>()));
            await using var scope = admin.Services.CreateAsyncScope();
            var provider = scope.ServiceProvider;
            var db = provider.GetRequiredService<ControlDb>();
            if (args is ["--list-reservations"])
            {
                foreach (var row in await db.ServiceReservations.AsNoTracking().OrderBy(r => r.OperationId).ToListAsync())
                    Console.WriteLine($"{row.OperatorId:D} {row.OperationId:D} resource={row.ResourceId} group={row.GroupId} whole={row.WholeGroup}");
                foreach (var row in await db.AgentOperations.AsNoTracking().Where(r => r.ActiveNode != null).ToListAsync())
                    Console.WriteLine($"agent {row.NodeId:D} {row.OperatorId:D} {row.OperationId:D} {row.Action} {row.State}");
            }
            else if (args is ["--release-agent-reservation", var nodeArg, var ownerText, var idText] &&
                Guid.TryParse(nodeArg, out var agentId) && Guid.TryParse(ownerText, out var owner) && Guid.TryParse(idText, out var id))
            {
                _ = provider.GetRequiredService<IServiceController>();
                await AgentControls.ReleaseChecked(db, agentId, owner, id, DateTimeOffset.UtcNow);
            }
            else if (args is ["--release-reservation", var actorId, var operationId] &&
                Guid.TryParse(actorId, out var actor) && Guid.TryParse(operationId, out var operation))
            {
                // Acquire the same process-state directory lease as the running supervisor.
                _ = provider.GetRequiredService<IServiceController>();
                await ServiceReservations.ReleaseChecked(db, actor, operation);
            }
            else throw new ArgumentException("Expected --list-reservations, --release-reservation OPERATOR_ID OPERATION_ID or --release-agent-reservation NODE_ID OPERATOR_ID OPERATION_ID.");
            return;
        }
        if (args.Any(a => a is "--probe-agent" or "--agent-result"))
        {
            if (args is not (["--probe-agent", _] or ["--agent-result", _]) ||
                !Guid.TryParse(args[1], out var probeId) || probeId == Guid.Empty)
                throw new ArgumentException("Expected --probe-agent OPERATION_ID or --agent-result OPERATION_ID.");
            await using var admin = Build(WebApplication.CreateBuilder(Array.Empty<string>()));
            await using var scope = admin.Services.CreateAsyncScope();
            var provider = scope.ServiceProvider;
            var probes = Selected(provider)?.Probes ?? provider.GetService<AgentProbes>() ?? throw new InvalidOperationException("Enable Agents first.");
            var probe = await probes.Lookup(provider.GetRequiredService<ControlDb>(), probeId, args[0] == "--probe-agent", default);
            Console.WriteLine($"operation={probe.OperationId:D} step={probe.StepId:D} status={probe.Status} " +
                $"patch={probe.Observation ?? "-"} instance={probe.InstanceIdentity:D} finishedUtcMs={probe.FinishedUtcMs}");
            return;
        }
        if (args.Any(a => a is "--approve-agent" or "--revoke-agent" or "--rotate-agent"))
        {
            if (args is not (["--approve-agent", _] or ["--revoke-agent"] or ["--rotate-agent", _, _]))
                throw new ArgumentException("Expected --approve-agent SHA256, --revoke-agent or --rotate-agent OLD_SHA256 NEW_SHA256.");
            await using var admin = Build(WebApplication.CreateBuilder(Array.Empty<string>()));
            await using var scope = admin.Services.CreateAsyncScope();
            var provider = scope.ServiceProvider;
            var registry = Selected(provider)?.Sessions ?? provider.GetRequiredService<AgentSessions>();
            var db = provider.GetRequiredService<ControlDb>();
            if (args.Length == 3) await registry.Rotate(db, args[1], args[2]);
            else await registry.Register(db, args.Length == 2 ? args[1] : null);
            return;
        }
        var initialize = args is ["--init-db"];
        var manage = args is ["--create-operator", _, _] or ["--disable-operator", _] or ["--enroll-mfa", _];
        if (!initialize && !manage && args.Any(a => a is "--init-db" or "--create-operator" or "--disable-operator" or "--enroll-mfa"))
            throw new ArgumentException("Expected --init-db, --create-operator LOGIN ROLE --disable-operator LOGIN or --enroll-mfa LOGIN.");
        var builder = WebApplication.CreateBuilder(initialize || manage ? Array.Empty<string>() : args);
        await using var app = Build(builder);
        if (manage)
        {
            var accounts = app.Services.GetRequiredService<Accounts>();
            if (args[0] == "--enroll-mfa")
            {
                if (Console.IsOutputRedirected) throw new InvalidOperationException("Enroll only from a private terminal.");
                Console.WriteLine(await accounts.Enroll(args[1], default));
            }
            else if (args[0] == "--disable-operator") await accounts.Disable(args[1], default);
            else
            {
                if (!Console.IsInputRedirected) throw new InvalidOperationException("Supply an operator password on redirected stdin.");
                var id = await accounts.Provision(args[1], int.Parse(args[2]), Console.ReadLine() ?? "", default);
                Console.WriteLine(id);
            }
            return;
        }
        await Prepare(app.Services, initialize);
        if (!initialize) await app.RunAsync();
    }

    internal static WebApplication Build(WebApplicationBuilder builder)
    {
        var services = builder.Services;
        var config = builder.Configuration;
        builder.Logging.AddFilter("OpenIddict", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Warning);
        var distributed = config.GetValue<bool>("Infrastructure:Enabled");
        builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = distributed ? 131072 : 16384);
        services.AddDbContextFactory<ControlDb>(o =>
        {
            if (config.GetConnectionString("ControlState") is { Length: > 0 } sql) o.UseSqlServer(sql);
            else if ((builder.Environment.IsDevelopment() || distributed && config.GetValue<bool>("Infrastructure:SingleHostSqlite")) && config.GetConnectionString("LocalState") is { Length: > 0 } local)
                o.UseSqlite(local);
            else throw new InvalidOperationException("Set ConnectionStrings:ControlState to a dedicated database.");
            o.UseOpenIddict();
        });
        services.Configure<ControlServerOptions>(config.GetSection("Control"));
        services.AddSingleton(TimeProvider.System);
        if (distributed) Infrastructure.Endpoints.Register(services, config);
        else
        {
            services.AddSingleton<IServiceController, LocalProcessController>();
            services.AddSingleton<IPlatformMonitor, LocalPlatformMonitor>();
            services.AddSingleton<IFileDeploy, LocalFileDeploy>();
            services.AddSingleton(new ControlMailbox { OnDequeued = (start, caller) => ControlTelemetry.Phase("mailbox.queue", start, caller) });
            services.AddHostedService<FourOpen.Hosting.ManagedProcessLifetime>();
            services.AddHostedService<ControlWorker>();
            if (config.GetValue<bool>("Control:DockerControl"))
            {
                services.AddSingleton<DockerControl>();
                services.AddHostedService(sp => sp.GetRequiredService<DockerControl>());
            }
            services.AddSingleton<AgentControls>();
            if (config.GetValue<bool>("Agents:Enabled"))
            {
                var agents = config.GetSection("Agents").Get<AgentOptions>(o => o.ErrorOnUnknownConfiguration = true)!;
                agents.Validate();
                services.AddSingleton(agents);
                services.PostConfigure<ControlServerOptions>(agents.BindPatch);
                if (agents.Nodes.Length > 0) services.AddSingleton<AgentFleet>();
                else
                {
                    services.AddSingleton<AgentSessions>();
                    services.AddSingleton<AgentProbes>();
                }
                services.AddHostedService<AgentListener>();
            }
        }
        services.AddSingleton<AccessPolicy>();
        services.AddSingleton<Sessions>();
        services.AddSingleton<AuditLog>();
        if (!distributed)
        {
            services.AddSingleton<AuditFilter>();
            services.AddSingleton<HistoryReader>();
        }
        // Keep the existing key ring and operator MFA data readable across the product rename.
        var keys = services.AddDataProtection().SetApplicationName("4Open.TControl");
        if (config["Identity:KeyDirectory"] is { Length: > 0 } directory)
            keys.PersistKeysToFileSystem(new DirectoryInfo(directory));
        if (!builder.Environment.IsDevelopment())
        {
            var certificate = X509CertificateLoader.LoadPkcs12FromFile(
                config["Identity:EncryptionFile"] ?? throw new InvalidOperationException("Configure Identity:EncryptionFile."),
                config["Identity:EncryptionPassword"], X509KeyStorageFlags.EphemeralKeySet);
            keys.ProtectKeysWithCertificate(certificate).UnprotectKeysWithAnyCertificate(certificate);
        }
        bool export = !string.IsNullOrWhiteSpace(config["OTEL_EXPORTER_OTLP_ENDPOINT"]);
        services.AddOpenTelemetry().ConfigureResource(r => r.AddService("FourOpen.Orchestrator.Host"))
            .WithTracing(o => { o.AddSource(ControlTelemetry.Name); if (export) o.AddOtlpExporter(); })
            .WithMetrics(o => { o.AddMeter(ControlTelemetry.Name); if (export) o.AddOtlpExporter(); });
        if (!distributed)
        {
            services.Configure<PolicyOptions>(config.GetSection("ServicePolicies"),
                binder => binder.ErrorOnUnknownConfiguration = true);
            services.AddSingleton<ServicePolicyEvaluator>();
            services.AddSingleton<Projection>();
            services.AddHostedService(sp => sp.GetRequiredService<Projection>());
            services.AddHostedService<SnapshotPublisher>();
            services.AddSingleton<ISettingsSink>(sp => sp.GetRequiredService<Projection>());
            services.AddSingleton<Commands>();
            services.AddSingleton<GameCommands>();
            services.AddHostedService(sp => sp.GetRequiredService<Commands>());
            builder.Host.UseWolverine(o => o.Discovery.DisableConventionalDiscovery().IncludeType(typeof(CommandHandler))
                .IncludeType(typeof(GameCommandHandler)));
        }
        Identity.Register(builder);
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = 429;
            o.AddPolicy("recovery", http => RateLimitPartition.GetFixedWindowLimiter(LoginProtection.Peer(http),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 12, Window = TimeSpan.FromMinutes(1) }));
            o.AddPolicy("login", http => RateLimitPartition.GetFixedWindowLimiter(http.Connection.RemoteIpAddress?.ToString() ?? "local",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1) }));
        });
        services.AddSignalR(o =>
        {
            o.MaximumReceiveMessageSize = 8192;
            o.MaximumParallelInvocationsPerClient = 4; // A slow World query must leave room for Probe on the same connection.
            o.AddFilter<AuditFilter>();
        }).AddMessagePackProtocol();
        var app = builder.Build();
        app.Use(async (http, next) =>
        {
            if (!http.Request.IsHttps) { http.Response.StatusCode = 400; return; }
            await next();
        });
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();
        Identity.Map(app);
        if (distributed)
        {
            Infrastructure.Endpoints.Map(app);
            return app;
        }
        app.MapHub<ControlHub>("/admin/v2", o =>
        {
            o.Transports = HttpTransportType.WebSockets;
            o.CloseOnAuthenticationExpiration = true;
            o.TransportSendTimeout = TimeSpan.FromSeconds(5);
        }).RequireAuthorization();
        return app;
    }

    internal static async Task Prepare(IServiceProvider provider, bool initialize)
    {
        await using var scope = provider.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<ControlDb>();
        if (initialize)
        {
            await Upgrade.Initialize(db);
            if (db.Database.IsSqlServer()) await db.Database.ExecuteSqlRawAsync(Accounts.Procedure);
            if (!await db.Settings.AnyAsync())
            {
                db.Settings.Add(new Settings { Enabled = services.GetRequiredService<IOptions<ControlServerOptions>>().Value.AutoStart });
                await db.SaveChangesAsync();
            }
            await InstanceRegistry.Synchronize(db, services.GetService<AgentOptions>());
            await Identity.RegisterClient(services.GetRequiredService<IOpenIddictApplicationManager>());
            return;
        }

        if (services.GetService<Infrastructure.Fleet>() != null) return;

        // Obtain the existing exclusive supervisor lease before touching live operations.
        _ = services.GetRequiredService<IServiceController>();
        if (services.GetService<AgentOptions>() is { } agents)
        {
            _ = await db.AgentOperations.AnyAsync();
            _ = await db.AgentVerifications.AnyAsync();
            if (agents.Nodes.Any(n => n.EnableControl)) _ = await db.AgentPolicies.AnyAsync();
            await InstanceRegistry.Synchronize(db, agents);
        }
        // Preview.8 needs a complete migration, including writes made while rolled back to preview.7.
        if (await db.ServiceActionReports.AnyAsync(r => !db.ServiceHistoryIndex.Any(h =>
                h.OperatorId == r.OperatorId && h.OperationId == r.OperationId && h.IsPrimary)))
            throw new InvalidOperationException("Run --init-db to complete the service history migration.");
        _ = await db.ServiceActionReports.FirstOrDefaultAsync();
        _ = await db.GameReports.Select(r => new { r.PreviewId, r.Deliveries }).FirstOrDefaultAsync();
        var settings = await db.Settings.SingleAsync(s => s.Id == 1);
        services.GetRequiredService<Projection>().Committed(settings.Value());
        await Commands.Recover(db, services.GetRequiredService<ControlMailbox>());
    }
}
