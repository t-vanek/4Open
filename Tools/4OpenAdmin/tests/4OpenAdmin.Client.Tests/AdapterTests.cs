using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Protocol;

namespace FourOpen.Admin.Client.Tests;

public sealed class AdapterTests
{
    [Fact]
    public async Task ControlProtocolHandlesFragmentedAndCoalescedFramesWithoutSockets()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = limit.Token;
        var (transport, server) = InMemoryTransport.CreatePair();
        await using var peer = server;
        await peer.ConnectAsync(ct);
        var client = new AdminClient(_ => transport, () => new ControlProtocol());
        var opening = client.ConnectAsync(new("local"), "GM", "ä".AsMemory(), LoginMode.Operator, ct);
        var request = new byte[128];
        var length = await peer.ReceiveAsync(request, ct);
        Assert.Equal(new PacketWriter(Msg.CT_OPLOGIN_REQ).WriteString("GM").WriteString("ä").ToArray(), request[..length]);
        var frames = new[]
        {
            new PacketWriter(Msg.CT_OPLOGIN_ACK).WriteByte(0).WriteByte(1).WriteUInt32(10),
            new PacketWriter(Msg.CT_MACHINELIST_ACK).WriteUInt32(0),
            new PacketWriter(Msg.CT_SERVICEAUTOSTART_ACK).WriteByte(1),
            new PacketWriter(Msg.CT_GROUPLIST_ACK).WriteUInt32(0),
            new PacketWriter(Msg.CT_SVRTYPELIST_ACK).WriteUInt32(0)
        }.SelectMany(p => p.ToArray()).ToArray();
        await peer.SendAsync(frames.AsMemory(0, 3), ct);
        await peer.SendAsync(frames.AsMemory(3), ct);
        length = await peer.ReceiveAsync(request, ct);
        Assert.Equal(new PacketWriter(Msg.CT_SERVICESTAT_REQ).ToArray(), request[..length]);
        await peer.SendAsync(new PacketWriter(Msg.CT_SERVICESTAT_ACK).WriteUInt32(0).ToArray(), ct);
        await using var session = await opening;
        Assert.Equal(10u, session.Info.ManagerId);
        Assert.True(session.Current.AutoStart);
        await peer.SendAsync(new byte[5], ct);
        await peer.DisconnectAsync();
        Assert.Equal(SessionEnd.ProtocolError, await session.Completion.WaitAsync(ct));
    }

    [Fact]
    public async Task ReplacementProtocolControlsLoginFramingAndRefreshCorrelation()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = limit.Token;
        var (transport, server) = InMemoryTransport.CreatePair();
        await using var peer = server;
        await peer.ConnectAsync(ct);
        var codec = new ByteProtocol();
        var client = new AdminClient(_ => transport, () => codec);
        var opening = client.ConnectAsync(new("local"), "a", "b".AsMemory(), LoginMode.Operator, ct);
        var buffer = new byte[1];
        Assert.Equal(1, await peer.ReceiveAsync(buffer, ct));
        Assert.Equal(7, buffer[0]);
        Assert.Equal(0, codec.Login[0]); // wire cleared its copy after the send
        await peer.SendAsync(new byte[] { 8, 10 }, ct);
        await using var session = await opening;
        Assert.Equal(1, await peer.ReceiveAsync(buffer, ct));
        Assert.Equal(9, buffer[0]);
        Assert.Equal(1, session.Current.Revision);
        await using var watcher = session.WatchAsync(ct).GetAsyncEnumerator();
        Assert.True(await watcher.MoveNextAsync());
        var refresh = session.RefreshServicesAsync(ct);
        Assert.Equal(1, await peer.ReceiveAsync(buffer, ct));
        Assert.Equal(9, buffer[0]);
        await peer.SendAsync(new byte[] { 11 }, ct);
        Assert.True(await watcher.MoveNextAsync());
        Assert.False(refresh.IsCompleted);
        await peer.SendAsync(new byte[] { 10 }, ct);
        Assert.Equal(3, (await refresh).Revision);
        await session.DisposeAsync();
        Assert.False(transport.IsConnected);
    }

    [Fact]
    public async Task ConcurrentSessionsHaveIndependentCodecState()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = limit.Token;
        var a = InMemoryTransport.CreatePair();
        var b = InMemoryTransport.CreatePair();
        await using var first = a.Server;
        await using var second = b.Server;
        await first.ConnectAsync(ct);
        await second.ConnectAsync(ct);
        var client = new AdminClient(e => e.Host == "a" ? a.Client : b.Client, () => new ByteProtocol());
        var loginA = client.ConnectAsync(new("a"), "a", "a".AsMemory(), LoginMode.Operator, ct);
        var loginB = client.ConnectAsync(new("b"), "b", "b".AsMemory(), LoginMode.Operator, ct);
        await second.SendAsync(new byte[] { 8, 10 }, ct);
        await using var sessionB = await loginB;
        await first.SendAsync(new byte[] { 8, 10 }, ct);
        await using var sessionA = await loginA;
        Assert.Equal(1, sessionA.Current.Revision);
        Assert.Equal(1, sessionB.Current.Revision);
        Assert.NotEqual(sessionA.Diagnostics.SessionId, sessionB.Diagnostics.SessionId);
        await sessionA.DisposeAsync();
        Assert.Null(sessionB.Diagnostics.EndReason);
        Assert.True(b.Client.IsConnected);
    }

    [Fact]
    public async Task DisposalCancelsABlockedSendAndReceive()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var (transport, server) = InMemoryTransport.CreatePair(1);
        await using var peer = server;
        await peer.ConnectAsync(limit.Token);
        var client = new AdminClient(_ => transport, () => new ByteProtocol());
        var opening = client.ConnectAsync(new("local"), "a", "b".AsMemory(), LoginMode.Operator, limit.Token);
        await peer.ReceiveAsync(new byte[1], limit.Token);
        await peer.SendAsync(new byte[] { 8, 10 }, limit.Token);
        await using var session = await opening;
        // The initial request still occupies the only slot in the outgoing queue.
        var pending = session.RefreshServicesAsync(limit.Token);
        await session.DisposeAsync().AsTask().WaitAsync(limit.Token);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => pending);
        Assert.Equal(SessionEnd.Disposed, await session.Completion);
        Assert.False(transport.IsConnected);
    }

    [Fact]
    public void DirectDecodingRejectsFrameWithInconsistentLength()
    {
        var protocol = new ControlProtocol();
        var frame = new PacketWriter(Msg.CT_SERVICEAUTOSTART_ACK).WriteByte(1).ToArray();
        PacketHeader.WriteSize(frame, 16);
        Assert.Throws<InvalidDataException>(() => protocol.DecodeUpdate(frame));
    }

    [Fact]
    public async Task CustomProtocolAddsParameterizedQueriesWithoutDispatcherChanges()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = limit.Token;
        var (transport, server) = InMemoryTransport.CreatePair();
        await using var peer = server;
        await peer.ConnectAsync(ct);
        var client = new AdminClient(_ => transport, () => new ProbeProtocol());
        var login = client.ConnectAsync(new("local"), "a", "b".AsMemory(), LoginMode.Operator, ct);
        await peer.SendAsync(new byte[] { 8, 10 }, ct);
        await using var session = await login;
        var buffer = new byte[1];
        await peer.ReceiveAsync(buffer, ct); // login
        await peer.ReceiveAsync(buffer, ct); // initial status

        var pending = Enumerable.Range(20, 64)
            .Select(i => session.Requests.SendAsync(new Probe((byte)i), ct)).ToArray();
        var shared = session.Requests.SendAsync(new Probe(20), ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.Requests.SendAsync(new Probe(100), ct));
        Assert.Equal(1, session.Diagnostics.Requests.Rejected);
        Assert.Equal(64, session.Diagnostics.Requests.Pending);
        for (byte i = 20; i < 84; i++)
        {
            Assert.Equal(1, await peer.ReceiveAsync(buffer, ct));
            Assert.Equal(i, buffer[0]);
            await peer.SendAsync(buffer, ct);
            ProbeReply reply = await pending[i - 20];
            Assert.Equal(i, reply.Value);
        }
        Assert.Same(await pending[0], await shared);
        Assert.Equal(1, session.Current.Revision);
    }

    private sealed record Probe(byte Value) : IRequest<ProbeReply>;
    private sealed record ProbeReply(byte Value) : IAdminMessage;

    private sealed class ProbeProtocol : ByteProtocol, IAdminProtocol
    {
        public void ValidateRequest(IRequest request, SessionInfo session)
        {
            if (request is not (GetServicesRequest or Probe)) throw new NotSupportedException();
        }

        public ReadOnlyMemory<byte> EncodeRequest(IRequest request) =>
            request is Probe probe ? new byte[] { probe.Value } : EncodeServiceRequest();

        public IAdminMessage DecodeMessage(byte[] frame) => frame[0] == 10
            ? new ServiceListResponse(DecodeUpdate(frame).Snapshot)
            : new ProbeReply(frame[0]);
    }

    // Intentionally has no Control header or message IDs. Each byte is one frame.
    private class ByteProtocol : IAdminProtocol
    {
        private readonly Queue<byte> _bytes = new();
        private int _revision;
        public byte[] Login { get; } = [7];
        public byte[] EncodeLogin(string user, ReadOnlySpan<char> password, LoginMode mode) => Login;
        public ReadOnlyMemory<byte> EncodeServiceRequest() => new byte[] { 9 };
        public bool HasBufferedData => _bytes.Count != 0;
        public void Append(ReadOnlySpan<byte> bytes)
        {
            foreach (var b in bytes) _bytes.Enqueue(b);
        }

        public bool TryReadFrame(out byte[] frame)
        {
            frame = _bytes.TryDequeue(out var b) ? [b] : [];
            return frame.Length == 1;
        }

        public SessionInfo DecodeLogin(byte[] frame, LoginMode mode) => frame[0] == 8
            ? new(mode, AdminRole.GmLevel3, null) : throw new InvalidDataException();

        public AdminUpdate DecodeUpdate(byte[] frame) =>
            new(new ClusterSnapshot(++_revision, DateTimeOffset.UtcNow, false,
                [], [], [], [], [], []), frame[0] == 10);
    }
}
