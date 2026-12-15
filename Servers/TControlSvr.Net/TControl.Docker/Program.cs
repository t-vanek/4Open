using FourOpen.Containers;

var builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.ConfigureKestrel(k =>
{
    k.ListenUnixSocket(ContainerWire.SocketPath);
    k.Limits.MaxRequestBodySize = 0;
});
builder.Logging.SetMinimumLevel(LogLevel.Warning);
var project = Environment.GetEnvironmentVariable("CONTROL_PROJECT") ?? "4open";
if (project.Length is 0 or > 48 || !project.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
    throw new InvalidOperationException("Invalid Compose project.");
using var client = ContainerWire.Connect("/var/run/docker.sock");
var engine = new Engine(client, project);
var app = builder.Build();
app.MapGet("/{service}", async (string service, CancellationToken token) =>
    await engine.Inspect(service, token) is { } target ? Results.Ok(target.State) : Results.NotFound());
app.MapPost("/{service}/{action}/{identity:guid}", async (string service, string action, Guid identity, CancellationToken token) =>
    Results.StatusCode(await engine.Change(service, action, identity, token)));
await app.RunAsync();
