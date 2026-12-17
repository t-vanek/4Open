using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using TMap.Server.Net;
using TMap.Server.Map;
using TMap.Data;
using Xunit;

namespace TMap.Server.Tests;

public sealed class MapShutdownTests
{
    [Fact]
    public async Task ManagedListenerWaitsForFinalDisconnectBeforeCompletingTheBatchWriter()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stop = new CancellationTokenSource();
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = new ClientListener(NullLogger.Instance) { Shutdown = new MapShutdown() };
        var task = listener.ListenAsync(port, (_, _) => ValueTask.CompletedTask, null, async _ =>
        {
            entered.SetResult();
            await released.Task.WaitAsync(limit.Token);
        }, stop.Token);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, limit.Token);
        client.Close();
        await entered.Task.WaitAsync(limit.Token);
        await stop.CancelAsync();
        Assert.False(task.IsCompleted);
        released.SetResult();
        await task.WaitAsync(limit.Token);
    }

    [Fact]
    public async Task ShutdownRequiresAnExplicitStopAndCompletedSqlBarrier()
    {
        var stop = new CancellationToken(true);
        var receipt = new MapShutdown();
        await receipt.Flush(() => Task.CompletedTask, false, stop);
        Assert.False(receipt.Confirmed);
        await receipt.Flush(() => Task.CompletedTask, true, default);
        Assert.False(receipt.Confirmed);
        await Assert.ThrowsAsync<IOException>(() => receipt.Flush(() => throw new IOException(), true, stop));
        Assert.False(receipt.Confirmed);
        var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = receipt.Flush(() => saving.Task, true, stop);
        Assert.False(receipt.Confirmed);
        saving.SetResult();
        await pending;
        Assert.True(receipt.Confirmed);
    }

    [Fact]
    public async Task FailedFinalDatabaseWritePreservesSnapshotAndBlocksShutdownConfirmation()
    {
        var options = new MapServerOptions();
        options.Db.GameConnectionString = "Server=127.0.0.1,1;Database=unreachable;User Id=fixture;Password=unused;Encrypt=False;Connect Timeout=1;ConnectRetryCount=0;Pooling=False";
        var state = new MapState();
        var service = new MapService(options, state, new FakeWorldSink(), new GameDatabase(options.Db.GameConnectionString),
            new TemplateStore(), NullLogger<MapService>.Instance) { SaveQueueStore = new MemorySaveQueueStore() };
        using var queue = Assert.IsType<SqlSaveQueue>(service.OpenSaveQueue());
        var receipt = new MapShutdown();
        var stop = new CancellationToken(true);
        var idle = new MapShutdown();
        await idle.Flush(service.SaveAllCharDataAsync, true, stop);
        Assert.True(idle.Confirmed);
        state.Register(new ClientSession(new FakeClientChannel())
        {
            IsMain = true, State = EnterState.InGame, CharId = 32,
            Char = new Character { CharId = 32, DbLoaded = true, Gold = 73 }
        });
        await Assert.ThrowsAsync<IOException>(() => receipt.Flush(service.SaveAllCharDataAsync, true, stop));
        Assert.False(receipt.Confirmed);
        Assert.Equal(73u, Assert.Single(queue.ReadPending()).Character!.Character.Gold);
    }

    [Fact]
    public async Task DisconnectFailureCannotBeMaskedByAnEmptyQueue()
    {
        var receipt = new MapShutdown();
        receipt.RecordFailure();
        await receipt.Flush(() => Task.CompletedTask, true, new CancellationToken(true));
        Assert.False(receipt.Confirmed);
    }
}
