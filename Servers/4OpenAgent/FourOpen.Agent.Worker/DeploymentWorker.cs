using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using FourOpen.Communication;
using FourOpen.Containers;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FourOpen.Agent.Worker;

internal sealed partial class PatchJournal
{
    internal async Task<StepResult> Execute(Work work, Func<ActionStep,Task<StepResult>> perform)
    {
        var step = work.Step;
        var unknown = new StepResult(step.OperationId, step.StepId, "Unknown", null);
        var digest = Names.Hash(step);
        if (step.OperationId == Guid.Empty || step.StepId == Guid.Empty || step.Revision < 1) return unknown;
        using (var db = Open())
        {
            using var c = db.CreateCommand();
            c.CommandText = """
                CREATE TABLE IF NOT EXISTS Deployments(Step TEXT PRIMARY KEY, Hash TEXT NOT NULL, Result TEXT);
                """;
            c.ExecuteNonQuery();
            c.Parameters.AddWithValue("$step", step.StepId);
            c.Parameters.AddWithValue("$hash", digest);
            c.CommandText = "INSERT OR IGNORE INTO Deployments(Step,Hash) VALUES($step,$hash)";
            if (work.LookupOnly || c.ExecuteNonQuery() != 1)
            {
                c.CommandText = "SELECT Result FROM Deployments WHERE Step=$step AND Hash=$hash";
                return c.ExecuteScalar() is string json ? JsonSerializer.Deserialize<StepResult>(json)! : unknown;
            }
        }
        var result = step.Deadline <= _clock.GetUtcNow() ? unknown with { Outcome = "Failed" } : await perform(step);
        if (result.StepId != step.StepId || result.OperationId != step.OperationId) return unknown;
        using var connection = Open();
        using var save = connection.CreateCommand();
        save.CommandText = "UPDATE Deployments SET Result=$json WHERE Step=$step AND Hash=$hash AND Result IS NULL";
        save.Parameters.AddWithValue("$step", step.StepId);
        save.Parameters.AddWithValue("$hash", digest);
        save.Parameters.AddWithValue("$json", JsonSerializer.Serialize(result));
        return save.ExecuteNonQuery() == 1 ? result : unknown;
    }
}

internal sealed class DeploymentWorker(IConfiguration config, ILogger<DeploymentWorker> log) : BackgroundService
{
    internal string ObserverPath { get; init; } = ContainerWire.ObserverPath;
    internal string ControllerPath { get; init; } = ContainerWire.SocketPath;
    protected override async Task ExecuteAsync(CancellationToken token)
    {
        string Read(string key) => config["Agent:" + key] ?? throw new InvalidDataException("Missing Agent:" + key);
        var routes = config.GetSection("Agent:Monitors").Get<Dictionary<string, Monitoring.MonitorClient>>() ?? [];
        var endpoint = new Uri(Read("Endpoint"));
        var journal = new PatchJournal(Read("JournalDirectory"), Read("EnvironmentId"), Guid.Parse(Read("NodeId")), TimeProvider.System);
        var hello = new Handshake(2, Read("Node"), Read("EnvironmentId"), Read("Instance"), Guid.NewGuid(), journal.Id);
        using var observer = ContainerWire.Connect(ObserverPath);
        using var controller = ContainerWire.Connect(ControllerPath);
        controller.Timeout = TimeSpan.FromMinutes(4);
        async Task<StepResult> Perform(ActionStep step)
        {
            if (step.Target.Node != hello.Node || step.Target.Environment != hello.Environment || step.Target.Instance != hello.Instance)
                return new(step.OperationId, step.StepId, "Failed", null);
            using var response = await controller.PostAsJsonAsync("execute", step, token);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<StepResult>(token) ?? throw new InvalidDataException();
        }

        int delay = 1;
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var cert = X509CertificateLoader.LoadPkcs12FromFile(Read("CertificateFile"),
                    config["Agent:CertificatePassword"], X509KeyStorageFlags.EphemeralKeySet);
                using var root = X509CertificateLoader.LoadCertificateFromFile(Read("ServerCa"));
                await using var hub = AgentWorker.Connect(endpoint, cert, root, deployment: true);
                await hub.StartAsync(token);
                var session = await hub.InvokeAsync<Session>("Open", hello, token);
                log.LogInformation("Registered deployment agent {Node}", hello.Node);
                long sequence = 0;
                while (!token.IsCancellationRequested)
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                    limit.CancelAfter(TimeSpan.FromSeconds(5));
                    var services = await observer.GetFromJsonAsync<Reading[]>("inventory", limit.Token)
                        ?? throw new InvalidDataException();
                    using var poll = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
                    poll.CancelAfter(TimeSpan.FromMilliseconds(1500));
                    await Parallel.ForEachAsync(Enumerable.Range(0, services.Length),
                        new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = limit.Token }, async (i, _) =>
                        {
                            var current = services[i];
                            if (!current.Managed || !current.Running || !routes.TryGetValue(current.Name, out var route)) return;
                            try
                            {
                                services[i] = current with { Metrics = await route.Read(current.Name, poll.Token) };
                            }
                            catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or
                                OperationCanceledException or System.Security.Authentication.AuthenticationException or
                                System.Security.Cryptography.CryptographicException or InvalidOperationException or ArgumentException)
                            {
                                log.LogDebug("Monitor unavailable for {Service}", current.Name);
                            }
                        });
                    var inventory = new Inventory(hello.Node, hello.Boot, session.Id, ++sequence, journal.Id, services);
                    var work = await hub.InvokeAsync<Work?>("Report", inventory, limit.Token);
                    delay = 1;
                    if (work == null)
                    {
                        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
                        wait.CancelAfter(TimeSpan.FromMilliseconds(session.ReportMs + 1000));
                        using var changes = await observer.GetAsync("changes", wait.Token);
                        if (!changes.IsSuccessStatusCode) await Task.Delay(session.ReportMs, token);
                    }
                    else
                    {
                        var result = await journal.Execute(work, Perform);
                        await hub.InvokeAsync("Complete", result, token);
                    }
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                log.LogWarning("Deployment connection interrupted ({Reason})", ex.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(delay), token);
                delay = Math.Min(30, delay * 2);
            }
        }
    }
}
