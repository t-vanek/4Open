using Serilog;
using TMap.Server;
using FourOpen.Mail;

var builder = Host.CreateApplicationBuilder(args);

builder.Logging.ClearProviders(); // Serilog is the sole sink (avoids duplicate console lines)
builder.Services.AddSerilog((services, lc) => lc
    .ReadFrom.Configuration(builder.Configuration)
    .Enrich.FromLogContext()
    .WriteTo.Console());

builder.Services.Configure<MapServerOptions>(builder.Configuration.GetSection("Map"));
builder.AddGameMail(builder.Configuration["Map:Db:GameConnectionString"], builder.Configuration["Map:Db:GlobalConnectionString"], world: false);
var shutdown = new MapShutdown();
var managed = Environment.GetEnvironmentVariable("FOUROPEN_MAP_SHUTDOWN") == "save-queue-v1";
if (managed)
{
    builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromMinutes(3));
    builder.Services.AddSingleton(shutdown);
}
builder.Services.AddHostedService<MapWorker>();
builder.Services.AddHostedService<FourOpen.Hosting.ManagedProcessLifetime>();

var host = builder.Build();
host.Run();
// BackgroundService.StopAsync can return on timeout even if the worker has not finished.
return managed && !shutdown.Confirmed ? 1 : Environment.ExitCode;
