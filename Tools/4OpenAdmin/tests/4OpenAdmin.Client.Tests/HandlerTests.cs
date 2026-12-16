using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Protocol;

namespace FourOpen.Admin.Client.Tests;

public sealed class HandlerTests
{
    private sealed record Query(byte Number) : IRequest<Reply>;
    private sealed record Reply(byte Number) : IAdminMessage;
    private sealed record Alert(byte Number) : IAdminEvent;

    // These private test IDs belong only to the in-memory peer.
    private sealed class QueryHandler : IRequestHandler<Query, Reply>
    {
        public ushort RequestId => 0xF101;
        public ushort ResponseId => 0xF102;
        public AdminRole RequiredRole => AdminRole.Control;
        public ReadOnlyMemory<byte> Encode(Query request) => new byte[] { request.Number };
        public Reply Decode(ReadOnlySpan<byte> payload) => payload.Length == 1
            ? new(payload[0]) : throw new InvalidDataException();
    }

    private const ushort AlertId = 0xF103;
    private static void Configure(ControlHandlers handlers)
    {
        handlers.RegisterQuery(new QueryHandler());
        handlers.RegisterEvent(AlertId, p => p.Length == 1 ? new Alert(p[0]) : throw new InvalidDataException());
    }

    [Fact]
    public void RegistrationIsPerInstanceAndCannotOverwriteRoutes()
    {
        ControlHandlers? saved = null;
        var protocol = new ControlProtocol(h =>
        {
            Configure(h);
            saved = h;
            Assert.Throws<InvalidOperationException>(() => h.RegisterQuery(new QueryHandler()));
            foreach (ushort id in new ushort[] { Msg.CT_STLOGIN_ACK, Msg.CT_AUTHORITY_ACK, Msg.CT_SERVICESTAT_ACK,
                Msg.CT_SERVICECHANGE_ACK, Msg.CT_SERVICEAUTOSTART_REQ, AlertId, 0xF101, 0xF102 })
                Assert.Throws<InvalidOperationException>(() => h.RegisterEvent(id, _ => null));
        });
        Assert.Throws<InvalidOperationException>(() => saved!.RegisterEvent(0xF104, _ => null));
        var packet = new PacketWriter(AlertId).WriteByte(42).ToArray();
        Assert.Equal(new Alert(42), protocol.DecodeMessage(packet));
        Assert.Null(new ControlProtocol().DecodeMessage(packet));
        Assert.Throws<NotSupportedException>(() => new ControlProtocol().EncodeRequest(new Query(1)));
    }

    [Theory]
    [InlineData((LoginMode)0, AdminRole.All)]
    [InlineData(LoginMode.Operator, AdminRole.User)]
    public void AdditionalQueriesFollowTheRoleAndSessionPolicy(LoginMode mode, AdminRole role)
    {
        var protocol = new ControlProtocol(Configure);
        Assert.Throws<UnauthorizedAccessException>(() =>
            protocol.ValidateRequest(new Query(7), new(mode, role, 1)));
    }

    [Fact]
    public void ServiceEventsContainPreviousAndNewStateWithoutChangingPriorSnapshots()
    {
        var protocol = new ControlProtocol();
        foreach (var id in new[] { Msg.CT_GROUPLIST_ACK, Msg.CT_SVRTYPELIST_ACK, Msg.CT_MACHINELIST_ACK })
            Assert.Null(protocol.DecodeMessage(new PacketWriter(id).WriteUInt32(1).WriteByte(1).WriteString("one").ToArray()));
        Assert.Null(protocol.DecodeMessage(new PacketWriter(Msg.CT_SERVICEAUTOSTART_ACK).WriteByte(0).ToArray()));
        var list = Assert.IsType<ServiceListResponse>(protocol.DecodeMessage(new PacketWriter(Msg.CT_SERVICESTAT_ACK)
            .WriteUInt32(1).WriteByte(1).WriteByte(1).WriteByte(1).WriteString("service").WriteByte(1)
            .WriteUInt32(Proto.SvcStopped).ToArray()));
        var key = Assert.Single(list.Snapshot.Services).Key;
        var packet = new PacketWriter(Msg.CT_SERVICECHANGE_ACK).WriteUInt32(key.Value).WriteUInt32(Proto.SvcRunning);
        Assert.Throws<InvalidDataException>(() => protocol.DecodeMessage(packet.WriteByte(3).ToArray()));
        var change = Assert.IsType<ServiceStatusChanged>(protocol.DecodeMessage(new PacketWriter(Msg.CT_SERVICECHANGE_ACK)
            .WriteUInt32(key.Value).WriteUInt32(Proto.SvcRunning).ToArray()));
        Assert.Equal(key, change.ServiceId);
        Assert.Equal(ServiceStatus.Stopped, change.Previous);
        Assert.Equal(ServiceStatus.Running, change.Current);
        Assert.Equal(change.Previous, list.Snapshot.Services[key].Status);
        Assert.Equal(change.Current, change.Snapshot.Services[key].Status);
        Assert.Equal(list.Snapshot.Revision + 1, change.Snapshot.Revision);
        var machine = Assert.IsType<MachineSampleReceived>(protocol.DecodeMessage(new PacketWriter(Msg.CT_PLATFORM_ACK)
            .WriteByte(1).WriteUInt32(32).WriteUInt32(42).WriteFloat(2.5f).ToArray()));
        Assert.Same(machine.Sample, machine.Snapshot.MachineSamples[machine.MachineId]);
    }

    [Fact]
    public async Task EventHandlerCanAwaitASecondQueryWhileFirstQueryIsInFlight()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = limit.Token;
        var (transport, server) = InMemoryTransport.CreatePair();
        await using var peer = server;
        await peer.ConnectAsync(ct);
        var reader = new Wire(peer, new ControlProtocol());
        var client = new AdminClient(_ => transport, () => new ControlProtocol(Configure));
        var opening = client.ConnectAsync(new("local"), "a", "b".AsMemory(), LoginMode.Operator, ct);
        await reader.ReceiveAsync(ct);
        await peer.SendAsync(new PacketWriter(Msg.CT_OPLOGIN_ACK).WriteByte(0).WriteByte(2).WriteUInt32(3).ToArray(), ct);
        await reader.ReceiveAsync(ct);
        await peer.SendAsync(new PacketWriter(AlertId).WriteByte(7).ToArray(), ct);
        foreach (var id in new[] { Msg.CT_GROUPLIST_ACK, Msg.CT_MACHINELIST_ACK, Msg.CT_SVRTYPELIST_ACK })
            await peer.SendAsync(new PacketWriter(id).WriteUInt32(0).ToArray(), ct);
        await peer.SendAsync(new PacketWriter(Msg.CT_SERVICEAUTOSTART_ACK).WriteByte(0).ToArray(), ct);
        var status = new PacketWriter(Msg.CT_SERVICESTAT_ACK).WriteUInt32(0).ToArray();
        await peer.SendAsync(status, ct);
        await using var session = await opening;
        var callback = new TaskCompletionSource<Task<Reply>>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var subscription = session.Events.Subscribe<Alert>(async (alert, token) =>
        {
            var next = session.Requests.SendAsync(new Query(alert.Number), token);
            callback.SetResult(next);
            await next;
        });
        var pending = session.RefreshServicesAsync(ct);
        Assert.Equal(Msg.CT_SERVICESTAT_REQ, PacketHeader.ReadId(await reader.ReceiveAsync(ct)));
        await peer.SendAsync(new PacketWriter(AlertId).WriteByte(48).ToArray(), ct);
        var fromEvent = await callback.Task.WaitAsync(ct);
        Assert.False(pending.IsCompleted);
        await peer.SendAsync(status, ct);
        await pending;
        Assert.Equal(new PacketWriter(0xF101).WriteByte(48).ToArray(), await reader.ReceiveAsync(ct));
        await peer.SendAsync(new PacketWriter(0xF102).WriteByte(49).ToArray(), ct);
        Assert.Equal(new Reply(49), await fromEvent.WaitAsync(ct));
        await session.DisposeAsync();
        await subscription.Completion.WaitAsync(ct);
        Assert.Null(subscription.Error);
    }
}
