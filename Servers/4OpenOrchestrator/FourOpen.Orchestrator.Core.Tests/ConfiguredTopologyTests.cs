using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using FourOpen.Orchestrator.Data;
using FourOpen.Orchestrator.Protocol;
using FourOpen.Orchestrator.Core.Control;
using Xunit;

namespace FourOpen.Orchestrator.Core.Tests;

public sealed class ConfiguredTopologyTests
{
    private sealed class GlobalFactAttribute : FactAttribute
    {
        public GlobalFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TCONTROL_TEST_GLOBAL")))
                Skip = "TCONTROL_TEST_GLOBAL is not configured.";
        }
    }

    [GlobalFact]
    public async Task ConfiguredServersOnlyKeepsGroupNamesWithoutDialingRestoredServers()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var cs = Environment.GetEnvironmentVariable("TCONTROL_TEST_GLOBAL")!;
        var db = new ControlDatabase(cs);
        var group = (await db.LoadGroupsAsync(ct)).First();
        Assert.NotEmpty(await db.LoadServersAsync(ct));
        var options = new ControlServerOptions
        {
            ConfiguredServersOnly = true,
            Db = { GlobalConnectionString = cs },
            Servers = { new() { Group = group.GroupId, Type = Proto.SVRGRP_WORLDSVR, Port = 3816, Name = "Local World" } }
        };
        var mailbox = new ControlMailbox();
        using var worker = new ControlWorker(Options.Create(options), NullLoggerFactory.Instance,
            new TestServiceController(), new TestPlatformMonitor(), new TestFileDeploy(), mailbox: mailbox);
        await worker.StartAsync(ct);
        try
        {
            while (true)
            {
                try
                {
                    var services = await mailbox.ExecuteAsync(s => s.State.Services.Values.ToArray(), ct);
                    var world = Assert.Single(services);
                    Assert.Equal("Local World", world.Name);
                    Assert.Equal(group.Name, world.Group.Name);
                    break;
                }
                catch (InvalidOperationException) when (worker.ExecuteTask is { IsCompleted: false })
                {
                    await Task.Delay(20, ct);
                }
            }
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }
}
