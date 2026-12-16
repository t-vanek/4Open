using FourOpen.Monitoring;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TLog.Server;

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders().AddJsonConsole();
builder.Services.Configure<MonitorOptions>(builder.Configuration.GetSection("Monitoring"));
builder.Services.AddHostedService<LogWorker>();
await builder.Build().RunAsync();
