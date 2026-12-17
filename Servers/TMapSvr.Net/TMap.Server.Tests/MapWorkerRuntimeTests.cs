using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using FourOpen.Game.Runtime;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TMap.Protocol;
using TMap.Protocol.Crypto;
using Xunit;

namespace TMap.Server.Tests;

public sealed class MapWorkerRuntimeTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EncryptedClientsAreDeniedWithoutSqlAndEveryConnectionDrainsOnStop(bool useRegion)
    {
        using var limit = new CancellationTokenSource(Watchdog);
        using var unavailableWorld = ReserveWorldPort();
        using var probe = new TcpListener(IPAddress.Any, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        var shutdown = new MapShutdown();
        using var events = new WorkerEvents();
        using var worker = CreateWorker(useRegion, port, unavailableWorld, events, shutdown);
        var clients = Enumerable.Range(0, 4).Select(_ => new TcpClient(AddressFamily.InterNetwork)).ToArray();
        try
        {
            probe.Stop();
            await worker.StartAsync(CancellationToken.None);
            var execution = Assert.IsAssignableFrom<Task>(worker.ExecuteTask);
            await Task.WhenAny(execution, events.Listening.Task).WaitAsync(limit.Token);
            if (execution.IsCompleted) await execution;
            Assert.True(await events.Listening.Task.WaitAsync(limit.Token));

            // Version mismatch produces an ACK but leaves the socket open. A valid request
            // reaches entry validation and must fail closed because this worker has no SQL.
            var streams = await Task.WhenAll(clients.Select((client, i) => ConnectAndCheckReply(client, port,
                (uint)(100 + i), i == 0 ? ConnectResult.Internal : ConnectResult.InvalidVer, limit.Token)));
            var reads = streams.Select(s => s.ReadAsync(new byte[1], limit.Token).AsTask()).ToArray();
            Assert.Equal(0, await reads[0]);
            Assert.All(reads.Skip(1), read => Assert.False(read.IsCompleted));
            Assert.False(shutdown.Confirmed);

            await worker.StopAsync(limit.Token);
            await execution.WaitAsync(limit.Token);
            Assert.All(await Task.WhenAll(reads), count => Assert.Equal(0, count));
            Assert.Equal(clients.Length, events.Disconnects);
            Assert.Empty(events.Errors);
            Assert.False(shutdown.Confirmed); // No SQL save barrier can have completed.
            Assert.Equal(useRegion, events.Drained.HasValue);
            if (events.Drained is { } stats)
            {
                Assert.Equal(1, stats.PeakConcurrency);
                Assert.Equal((0, 0, 0, 0L, 0L), (stats.Items, stats.Reservations, stats.Disconnects, stats.Rejected, stats.Failures));
                Assert.True(stats.Processed >= clients.Length * 2); // one packet and one disconnect per client
            }

            using var afterStop = new TcpClient(AddressFamily.InterNetwork);
            var refused = await Assert.ThrowsAsync<SocketException>(async () =>
                await afterStop.ConnectAsync(IPAddress.Loopback, port, limit.Token));
            Assert.Equal(SocketError.ConnectionRefused, refused.SocketErrorCode);
        }
        finally
        {
            foreach (var client in clients) client.Dispose();
            if (worker.ExecuteTask is { IsCompleted: false })
                await worker.StopAsync(CancellationToken.None).WaitAsync(Watchdog);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedBindEndsWorkerWithoutWaitingForAnExternalStopOrConfirmingASave(bool useRegion)
    {
        using var unavailableWorld = ReserveWorldPort();
        using var occupied = new TcpListener(IPAddress.Any, 0) { ExclusiveAddressUse = true };
        occupied.Start();
        var shutdown = new MapShutdown();
        using var events = new WorkerEvents();
        using var worker = CreateWorker(useRegion, ((IPEndPoint)occupied.LocalEndpoint).Port, unavailableWorld, events, shutdown);
        try
        {
            var error = await Assert.ThrowsAsync<SocketException>(async () =>
            {
                await worker.StartAsync(CancellationToken.None);
                await worker.ExecuteTask!.WaitAsync(Watchdog);
            });
            // Windows can return WSAEACCES for a socket held with exclusive address use.
            Assert.True(error.SocketErrorCode == SocketError.AddressAlreadyInUse ||
                OperatingSystem.IsWindows() && error.SocketErrorCode == SocketError.AccessDenied);
            Assert.False(events.Listening.Task.IsCompleted);
            Assert.False(shutdown.Confirmed);
        }
        finally
        {
            if (worker.ExecuteTask is { IsCompleted: false })
                await worker.StopAsync(CancellationToken.None).WaitAsync(Watchdog);
        }
    }

    // A bound, non-listening loopback port cannot accidentally route this worker to a running World.
    private static Socket ReserveWorldPort()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return socket;
    }

    private static MapWorker CreateWorker(bool useRegion, int port, Socket world, ILoggerFactory logger, MapShutdown shutdown)
        => new(Options.Create(new MapServerOptions
        {
            UseRegionRuntime = useRegion, Port = port, WorldIp = IPAddress.Loopback.ToString(),
            WorldPort = ((IPEndPoint)world.LocalEndPoint!).Port
        }), logger, shutdown: shutdown);

    private static async Task<NetworkStream> ConnectAndCheckReply(TcpClient client, int port, uint id,
        ConnectResult expected, CancellationToken token)
    {
        await client.ConnectAsync(IPAddress.Loopback, port, token);
        var stream = client.GetStream();
        var version = expected == ConnectResult.InvalidVer ? (ushort)0 : Proto.ClientVersion;
        var packet = MapTestHarness.ConnectReq(id, id + 100, id + 200, version: version);
        // Client direction from PacketCodecTests. The first message on each socket uses sequence 1.
        new SessionCipher().EncryptOutbound(packet, packet.Length);
        Rc4.Apply(ProtocolKeys.Rc4Key, packet, packet.Length);
        PacketHeader.WriteSize(packet, (ushort)packet.Length);
        await stream.WriteAsync(packet, token);

        var reply = new PacketWriter(Msg.CS_CONNECT_ACK).WriteByte((byte)expected).WriteByte(0).ToArray();
        new SessionCipher().EncryptOutbound(reply, reply.Length);
        var received = new byte[reply.Length];
        await stream.ReadExactlyAsync(received, token);
        Assert.Equal(reply, received);
        return stream;
    }

    // The listener's structured event lets the test wait for a successful bind.
    private sealed class WorkerEvents : ILoggerFactory, ILogger
    {
        internal readonly TaskCompletionSource<bool> Listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ConcurrentQueue<string> Errors = new();
        internal int Disconnects;
        internal RegionStats? Drained;
        public ILogger CreateLogger(string categoryName) => this;
        public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException();
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? error,
            Func<TState, Exception?, string> format)
        {
            if (level >= LogLevel.Error) Errors.Enqueue(format(state, error));
            if (state is not IEnumerable<KeyValuePair<string, object?>> fields) return;
            foreach (var (key, value) in fields)
            {
                if (key == "Crypt" && value is bool encrypted) Listening.TrySetResult(encrypted);
                if (key == "Stats" && value is RegionStats stats) Drained = stats;
                if (key == "{OriginalFormat}" && value is "Client char {Char} disconnected.")
                    Interlocked.Increment(ref Disconnects);
            }
        }
    }
}
