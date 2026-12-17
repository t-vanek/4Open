using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace FourOpen.Agent.Worker;

internal static class Program
{
    public static async Task Main(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        if (builder.Configuration.GetValue<bool>("Infrastructure:Enabled"))
            builder.Services.AddHostedService<DeploymentWorker>();
        else
        {
            builder.Services.AddSingleton<PatchMonitor>();
            builder.Services.AddHostedService<AgentWorker>();
        }
        await builder.Build().RunAsync();
    }
}
