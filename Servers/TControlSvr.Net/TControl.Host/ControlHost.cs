global using FourOpen.Control.Contracts.V2;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;
using TControl.Server;
using TControl.Server.Control;
using TControl.Server.Ops;
using Wolverine;
using System.Security.Cryptography.X509Certificates;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using OpenTelemetry.Resources;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.DataProtection;

namespace TControl.Host;

public static class ControlHost
{
    public static async Task Main(string[] args)
    {
        if (args.Contains("--export-profile"))
        {
            if (args is not ["--export-profile", var name] || string.IsNullOrWhiteSpace(name) ||
                name.Length > 60 || name != name.Trim() || name.Any(char.IsControl))
                throw new ArgumentException("Expected --export-profile NAME.");
            var config = WebApplication.CreateBuilder(Array.Empty<string>()).Configuration;
            if (!Uri.TryCreate(config["Identity:Issuer"], UriKind.Absolute, out var issuer) ||
                issuer.Scheme != "https" || issuer.Port == 0 || !issuer.IsWellFormedOriginalString() ||
                issuer.UserInfo != "" || issuer.AbsolutePath != "/" || issuer.Query != "" || issuer.Fragment != "")
                throw new InvalidOperationException("Set Identity:Issuer to the public HTTPS origin of TControl.");
            var profile = new { Name = name, Issuers = new[] { issuer.AbsoluteUri } };
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { Profiles = new[] { profile } }));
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
        builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 16384);
        services.AddDbContextFactory<ControlDb>(o =>
        {
            if (config.GetConnectionString("ControlState") is { Length: > 0 } sql) o.UseSqlServer(sql);
            else if (builder.Environment.IsDevelopment() && config.GetConnectionString("LocalState") is { Length: > 0 } local)
                o.UseSqlite(local);
            else throw new InvalidOperationException("Set ConnectionStrings:ControlState to a dedicated database.");
            o.UseOpenIddict();
        });
        services.Configure<ControlServerOptions>(config.GetSection("Control"));
        services.AddSingleton<IServiceController, LocalProcessController>();
        services.AddSingleton<IPlatformMonitor, LocalPlatformMonitor>();
        services.AddSingleton<IFileDeploy, LocalFileDeploy>();
        services.AddSingleton<ControlMailbox>();
        services.AddHostedService<FourOpen.Hosting.ManagedProcessLifetime>();
        services.AddHostedService<ControlWorker>();
        if (config.GetValue<bool>("Control:DockerControl"))
        {
            services.AddSingleton<DockerControl>();
            services.AddHostedService(sp => sp.GetRequiredService<DockerControl>());
        }
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<AccessPolicy>();
        services.AddSingleton<AuditLog>();
        services.AddSingleton<AuditFilter>();
        services.AddSingleton<HistoryReader>();
        services.AddSingleton<Sessions>();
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
        services.AddOpenTelemetry().ConfigureResource(r => r.AddService("TControl.Host"))
            .WithTracing(o => { o.AddSource(ControlTelemetry.Name); if (export) o.AddOtlpExporter(); })
            .WithMetrics(o => { o.AddMeter(ControlTelemetry.Name); if (export) o.AddOtlpExporter(); });
        services.Configure<PolicyOptions>(config.GetSection("ServicePolicies"),
            binder => binder.ErrorOnUnknownConfiguration = true);
        services.AddSingleton<ServicePolicyEvaluator>();
        services.AddSingleton<Projection>();
        services.AddHostedService(sp => sp.GetRequiredService<Projection>());
        services.AddSingleton<ISettingsSink>(sp => sp.GetRequiredService<Projection>());
        services.AddSingleton<Commands>();
        services.AddSingleton<GameCommands>();
        services.AddHostedService(sp => sp.GetRequiredService<Commands>());
        builder.Host.UseWolverine(o => o.Discovery.DisableConventionalDiscovery().IncludeType(typeof(CommandHandler))
            .IncludeType(typeof(GameCommandHandler)));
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
            await Identity.RegisterClient(services.GetRequiredService<IOpenIddictApplicationManager>());
            return;
        }

        // Obtain the existing exclusive supervisor lease before touching live operations.
        _ = services.GetRequiredService<IServiceController>();
        // Preview.8 needs a complete migration, including writes made while rolled back to preview.7.
        if (await db.ServiceActionReports.AnyAsync(r => !db.ServiceHistoryIndex.Any(h =>
                h.OperatorId == r.OperatorId && h.OperationId == r.OperationId && h.IsPrimary)))
            throw new InvalidOperationException("Run --init-db to complete the service history migration.");
        _ = await db.ServiceActionReports.FirstOrDefaultAsync();
        _ = await db.GameReports.Select(r => new { r.PreviewId, r.Deliveries }).FirstOrDefaultAsync();
        var settings = await db.Settings.SingleAsync(s => s.Id == 1);
        services.GetRequiredService<Projection>().Committed(settings.Value());
        await Commands.Recover(db);
    }
}
