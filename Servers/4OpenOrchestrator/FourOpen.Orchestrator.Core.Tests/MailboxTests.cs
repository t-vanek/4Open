using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using FourOpen.Orchestrator.Protocol;
using FourOpen.Orchestrator.Core.Control;
using Xunit;

namespace FourOpen.Orchestrator.Core.Tests;

public sealed class MailboxTests
{
    [Fact]
    public async Task AdminModeLeavesLegacyPortUnusedAndSerializesWorldStop()
    {
        using var reserved = new TcpListener(IPAddress.Loopback, 0);
        reserved.Start();
        var controller = new GatedServiceController();
        var mailbox = new ControlMailbox();
        var options = new ControlServerOptions { Port = ((IPEndPoint)reserved.LocalEndpoint).Port };
        foreach (byte type in new byte[] { 3, 4 })
            options.Servers.Add(new ConfiguredServer
            {
                Port = ProcessOperationTests.FreePort(), Group = 1, Type = type, ServerId = 1,
                Process = new LocalProcessOptions()
            });
        using var worker = new ControlWorker(Options.Create(options), NullLoggerFactory.Instance, controller,
            new TestPlatformMonitor(), new TestFileDeploy(), mailbox: mailbox);
        using var timeout = new CancellationTokenSource(ControlHarness.Timeout);
        var token = timeout.Token;
        await worker.StartAsync(token);
        try
        {
            var world = Proto.MakeSvrId(1, 3, 1);
            var map = Proto.MakeSvrId(1, 4, 1);
            while (true)
            {
                try
                {
                    Assert.Equal(2, await mailbox.ExecuteAsync(s => s.State.Services.Count, token));
                    break;
                }
                catch (InvalidOperationException) { await Task.Delay(20, token); }
            }
            var stop = await mailbox.ExecuteAsync(s => s.ManageProcessAsync(world, false), token);
            await controller.Entered.Task.WaitAsync(token);
            Assert.False(await (await mailbox.ExecuteAsync(s => s.ManageProcessAsync(map, true), token)));
            controller.Finish.TrySetResult(true);
            Assert.True(await stop.WaitAsync(token));
            Assert.True(await mailbox.ExecuteAsync(s => s.State.Services.Values.All(v => !v.ManagerControl), token));
            Assert.True(await (await mailbox.ExecuteAsync(s => s.ManageProcessAsync(world, true), token)));
            Assert.Equal(1, controller.Starts);
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }
}
