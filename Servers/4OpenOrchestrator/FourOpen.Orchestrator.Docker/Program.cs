using FourOpen.Containers;

var builder = WebApplication.CreateSlimBuilder(args);
var inventory = Environment.GetEnvironmentVariable("CONTROL_OBSERVE_SERVICES");
if (inventory is not (null or "1")) throw new InvalidOperationException("Invalid observer mode.");
var observePatch = inventory != null || Environment.GetEnvironmentVariable("CONTROL_OBSERVE_PATCH_ONLY") == "1";
var agentControl = Environment.GetEnvironmentVariable("CONTROL_AGENT") == "1";
if (agentControl && observePatch) throw new InvalidOperationException("Keep the observer read-only.");
builder.WebHost.ConfigureKestrel(k =>
{
    k.ListenUnixSocket(observePatch ? ContainerWire.ObserverPath : ContainerWire.SocketPath);
    k.Limits.MaxRequestBodySize = 0;
});
builder.Logging.SetMinimumLevel(LogLevel.Warning);
var project = Environment.GetEnvironmentVariable("CONTROL_PROJECT") ?? "4open";
if (project.Length is 0 or > 48 || !project.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
    throw new InvalidOperationException("Invalid Compose project.");
using var client = ContainerWire.Connect("/var/run/docker.sock");
var engine = new Engine(client, project);
var app = builder.Build();
DockerRoutes.Map(app, engine, observePatch, inventory != null, agentControl);
if ((observePatch || agentControl) && OperatingSystem.IsLinux())
{
    await app.StartAsync();
    File.SetUnixFileMode(observePatch ? ContainerWire.ObserverPath : ContainerWire.SocketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite |
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite);
    await app.WaitForShutdownAsync();
}
else await app.RunAsync();

internal static class DockerRoutes
{
    internal static void Map(WebApplication app, Engine engine, bool observePatch, bool inventory = false, bool agentControl = false)
    {
        if (observePatch || inventory)
        {
            if (inventory)
                app.MapGet("/observe/{address}", async (uint address, CancellationToken token) =>
                    await engine.Observe(address, token) is { } observed ? Results.Ok(observed.State) : Results.NotFound());
            app.MapGet("/patchsvr", async (CancellationToken token) =>
                await engine.Inspect("patchsvr", token) is { } target ? Results.Ok(target.State) : Results.NotFound());
        }
        else if (agentControl)
        {
            app.MapPost("/assigned/{address}/{action}/{identity:guid}/{startByUtcMs:long}",
                async (uint address, string action, Guid identity, long startByUtcMs, CancellationToken token) =>
                    Results.StatusCode(await engine.ChangeAssigned(address, action, identity, startByUtcMs, token)));
        }
        else
        {
            app.MapGet("/{service}", async (string service, CancellationToken token) =>
                await engine.Inspect(service, token) is { } target ? Results.Ok(target.State) : Results.NotFound());
            app.MapPost("/{service}/{action}/{identity:guid}", async (string service, string action, Guid identity, CancellationToken token) =>
                Results.StatusCode(await engine.Change(service, action, identity, token)));
        }
    }
}
