using System.Net;
using System.Net.Sockets;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Protocol;

namespace FourOpen.Admin.IntegrationTests;

// A scripted peer controls the exact timing of responses and disconnections.
public sealed class SessionTests : IAsyncLifetime
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(10));
    private readonly Task<TcpClient> _accept;
    private TcpClient? _peer;
    private readonly Task<IAdminSession> _login;
    private CancellationToken Ct => _deadline.Token;
    private NetworkStream Stream => _peer!.GetStream();
    private static readonly byte[] Status = new PacketWriter(Msg.CT_SERVICESTAT_ACK).WriteUInt32(0).ToArray();

    public SessionTests()
    {
        _listener.Start();
        var endpoint = new ControlEndpoint("127.0.0.1", ((IPEndPoint)_listener.LocalEndpoint).Port);
        _login = new AdminClient(TimeSpan.FromSeconds(2)).ConnectAsync(endpoint, "a", "b".AsMemory(), LoginMode.Operator, Ct);
        _accept = _listener.AcceptTcpClientAsync(Ct).AsTask();
    }

    private async Task<IAdminSession> OpenAsync()
    {
        _peer = await _accept;
        await Stream.ReadExactlyAsync(new byte[PacketHeader.Size + 10], Ct);
        var frames = new[]
        {
            new PacketWriter(Msg.CT_OPLOGIN_ACK).WriteByte(0).WriteByte(1).WriteUInt32(1).ToArray(),
            new PacketWriter(Msg.CT_GROUPLIST_ACK).WriteUInt32(0).ToArray(),
            new PacketWriter(Msg.CT_MACHINELIST_ACK).WriteUInt32(0).ToArray(),
            new PacketWriter(Msg.CT_SVRTYPELIST_ACK).WriteUInt32(0).ToArray(),
            new PacketWriter(Msg.CT_SERVICEAUTOSTART_ACK).WriteByte(0).ToArray()
        }.SelectMany(p => p).ToArray();
        await Stream.WriteAsync(frames.AsMemory(0, 7), Ct);
        await Stream.WriteAsync(frames.AsMemory(7), Ct);
        await ExpectStatusAsync();
        await Stream.WriteAsync(Status, Ct);
        return await _login;
    }

    private async Task ExpectStatusAsync()
    {
        var request = new byte[PacketHeader.Size];
        await Stream.ReadExactlyAsync(request, Ct);
        Assert.Equal(Msg.CT_SERVICESTAT_REQ, PacketHeader.ReadId(request));
    }

    [Fact]
    public async Task WatchersReceiveInitialAndLatestEvenIfOneIsSlow()
    {
        await using var session = await OpenAsync();
        await using var slow = session.WatchAsync(Ct).GetAsyncEnumerator();
        await using var fast = session.WatchAsync(Ct).GetAsyncEnumerator();
        Assert.True(await slow.MoveNextAsync());
        Assert.True(await fast.MoveNextAsync());
        Assert.Same(fast.Current, slow.Current);
        foreach (var flag in new byte[] { 1, 0, 1 })
        {
            await Stream.WriteAsync(new PacketWriter(Msg.CT_SERVICEAUTOSTART_ACK).WriteByte(flag).ToArray(), Ct);
            Assert.True(await fast.MoveNextAsync());
            Assert.Equal(flag != 0, fast.Current.AutoStart);
        }
        Assert.True(await slow.MoveNextAsync());
        Assert.Same(fast.Current, slow.Current);
        _peer!.Close();
        Assert.False(await slow.MoveNextAsync());
        Assert.Equal(SessionEnd.RemoteClosed, await session.Completion.WaitAsync(Ct));
    }

    [Fact]
    public async Task ConcurrentRefreshesShareRequestAndCancellingOneDoesNotCancelOthers()
    {
        await using var session = await OpenAsync();
        using var cancel = new CancellationTokenSource();
        var first = session.RefreshServicesAsync(cancel.Token);
        var second = session.RefreshServicesAsync(Ct);
        var third = session.RefreshServicesAsync(Ct);
        await ExpectStatusAsync();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Stream.WriteAsync(Status, Ct);
        Assert.Same(await second, await third);
        Assert.False(Stream.DataAvailable);
    }

    [Fact]
    public async Task InvalidResponseStopsSessionAndPreservesPreviousSnapshot()
    {
        await using var session = await OpenAsync();
        var before = session.Current;
        var pending = session.RefreshServicesAsync(Ct);
        await ExpectStatusAsync();
        await Stream.WriteAsync(new PacketWriter(Msg.CT_SERVICESTAT_ACK).WriteUInt32(1).ToArray(), Ct);
        await Assert.ThrowsAsync<InvalidDataException>(() => pending);
        Assert.Same(before, session.Current);
        Assert.Equal(SessionEnd.ProtocolError, await session.Completion.WaitAsync(Ct));
    }

    [Fact]
    public async Task LostRefreshDoesNotLeaveAPendingRequest()
    {
        await using var session = await OpenAsync();
        await Assert.ThrowsAsync<TimeoutException>(() => session.RefreshServicesAsync(Ct));
        Assert.Equal(SessionEnd.Timeout, await session.Completion.WaitAsync(Ct));
    }

    [Fact]
    public async Task MissingLoginResponseTimesOut()
    {
        await Assert.ThrowsAsync<TimeoutException>(() => _login);
    }

    [Fact]
    public async Task DisposeEndsPendingWorkAndIsIdempotent()
    {
        await using var session = await OpenAsync();
        var pending = session.RefreshServicesAsync(Ct);
        await ExpectStatusAsync();
        await session.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => pending);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.RefreshServicesAsync(Ct));
        Assert.Equal(SessionEnd.Disposed, await session.Completion.WaitAsync(Ct));
    }

    [Fact]
    public async Task CancellingInitializationClosesConnection()
    {
        _peer = await _accept;
        await Stream.ReadExactlyAsync(new byte[PacketHeader.Size + 10], Ct);
        await Stream.WriteAsync(new PacketWriter(Msg.CT_OPLOGIN_ACK).WriteByte(0).WriteByte(1).WriteUInt32(1).ToArray(), Ct);
        await ExpectStatusAsync();
        _deadline.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _login);
        Assert.Equal(0, await Stream.ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        _deadline.Cancel();
        try { (await _accept).Dispose(); }
        catch (OperationCanceledException) { }
        _listener.Stop();
        _deadline.Dispose();
    }
}
