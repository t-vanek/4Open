using Serilog;
using TPatch.Server;

var builder = Host.CreateApplicationBuilder(args);

builder.Logging.ClearProviders(); // Serilog is the sole sink (avoids duplicate console lines)
builder.Services.AddSerilog((services, lc) => lc
    .ReadFrom.Configuration(builder.Configuration)
    .Enrich.FromLogContext()
    .WriteTo.Console());

builder.Services.Configure<PatchServerOptions>(builder.Configuration.GetSection("Patch"));
builder.Services.AddHostedService<PatchWorker>();
builder.Services.AddHostedService<FourOpen.Hosting.ManagedProcessLifetime>();

builder.Services.Configure<FourOpen.Monitoring.MonitorOptions>(builder.Configuration.GetSection("Monitoring"));

var host = builder.Build();
host.Run();
