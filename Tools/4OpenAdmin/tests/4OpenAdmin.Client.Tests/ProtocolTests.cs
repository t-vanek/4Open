using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Protocol;

namespace FourOpen.Admin.Client.Tests;

public sealed class ProtocolTests
{
    [Fact]
    public async Task RetiredModeCannotSilentUpgradeOrFallBackToStatusLogin()
    {
        var protocol = new ControlProtocol();
        Assert.Throws<ArgumentOutOfRangeException>(() => protocol.EncodeLogin("op", "test", (LoginMode)0));
        Assert.Throws<InvalidDataException>(() => protocol.DecodeLogin(
            new PacketWriter(Msg.CT_STLOGIN_ACK).WriteByte(0).WriteByte(1).ToArray(), LoginMode.Operator));
        var client = new AdminClient(_ => throw new Exception("Must not open a transport"), () => protocol);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.ConnectAsync(new("local"), "op", "test".AsMemory(), (LoginMode)0));
    }

    [Theory]
    [InlineData(LoginMode.Operator, Msg.CT_OPLOGIN_REQ)]
    public void LoginMatchesControlEncoding(LoginMode mode, ushort id)
    {
        var expected = new PacketWriter(id).WriteString("André").WriteString("ä").ToArray();
        Assert.Equal(expected, new ControlProtocol().EncodeLogin("André", "ä", mode));
    }

    [Theory]
    [InlineData("  ", "x")]
    [InlineData("admin", "")]
    [InlineData("admin", "č")]
    [InlineData("č", "x")]
    [InlineData("admin", "a\0b")]
    public void InvalidCredentialsRejected(string name, string password) =>
        Assert.Throws<ArgumentException>(() => new ControlProtocol().EncodeLogin(name, password, LoginMode.Operator));

    [Theory]
    [InlineData(0, 1)]
    [InlineData(8, 1)]
    [InlineData(1, 0)]
    public void InvalidManagerIsNotAuthenticated(byte role, uint id)
    {
        var packet = new PacketWriter(Msg.CT_OPLOGIN_ACK).WriteByte(0).WriteByte(role).WriteUInt32(id).ToArray();
        Assert.Throws<InvalidDataException>(() => new ControlProtocol().DecodeLogin(packet, LoginMode.Operator));
    }

    [Theory]
    [InlineData(15, false)]
    [InlineData(16, true)]
    [InlineData(65534, true)]
    [InlineData(65535, false)]
    public async Task FramingLimits(int size, bool accepted)
    {
        var bytes = new byte[Math.Max(size, 16)];
        PacketHeader.WriteSize(bytes, (ushort)size);
        var protocol = new ControlProtocol();
        await using var receiver = await BufferedPeerAsync(bytes);
        var wire = new Wire(receiver, protocol);
        if (accepted) Assert.Equal(bytes, await wire.ReceiveAsync(default));
        else await Assert.ThrowsAsync<InvalidDataException>(() => wire.ReceiveAsync(default).AsTask());
    }

    [Fact]
    public async Task PartialFrameAtEofFails()
    {
        await using var receiver = await BufferedPeerAsync(new byte[8]);
        var wire = new Wire(receiver, new ControlProtocol());
        await Assert.ThrowsAsync<InvalidDataException>(() => wire.ReceiveAsync(default).AsTask());
    }

    private static async Task<ITransport> BufferedPeerAsync(byte[] bytes)
    {
        var (receiver, peer) = InMemoryTransport.CreatePair();
        await receiver.ConnectAsync();
        await peer.ConnectAsync();
        await peer.SendAsync(bytes);
        await peer.DisposeAsync();
        return receiver;
    }

    [Fact]
    public void TopologyIsRequiredButCanBeEmpty()
    {
        var state = new ControlProtocol();
        foreach (var id in new[] { Msg.CT_SERVICESTAT_ACK, Msg.CT_MACHINELIST_ACK,
            Msg.CT_SVRTYPELIST_ACK, Msg.CT_GROUPLIST_ACK })
            Assert.Null(state.DecodeUpdate(new PacketWriter(id).WriteUInt32(0).ToArray()));
        var snapshot = state.DecodeUpdate(new PacketWriter(Msg.CT_SERVICEAUTOSTART_ACK).WriteByte(0).ToArray());
        Assert.NotNull(snapshot);
        Assert.Empty(snapshot.Snapshot.Services);
        Assert.Empty(snapshot.Snapshot.ServiceSamples);
    }

    [Fact]
    public void EarlySamplesAreAssociatedByIdAndOldSnapshotsDoNotChange()
    {
        var state = new ControlProtocol();
        foreach (var id in new[] { Msg.CT_MACHINELIST_ACK, Msg.CT_SVRTYPELIST_ACK, Msg.CT_GROUPLIST_ACK })
            state.DecodeUpdate(new PacketWriter(id).WriteUInt32(1).WriteByte(1).WriteString("one").ToArray());
        state.DecodeUpdate(new PacketWriter(Msg.CT_SERVICEAUTOSTART_ACK).WriteByte(1).ToArray());
        var key = Proto.MakeSvrId(1, 1, 1);
        foreach (var id in new[] { key, 42u })
            state.DecodeUpdate(new PacketWriter(Msg.CT_SERVICEDATA_ACK).WriteUInt32(id)
                .WriteUInt32(8).WriteUInt32(6).WriteUInt32(22).WriteUInt32(3)
                .WriteInt64(123).WriteUInt32(4).WriteInt64(0).WriteUInt32(5).ToArray());
        var initial = state.DecodeUpdate(new PacketWriter(Msg.CT_SERVICESTAT_ACK).WriteUInt32(1)
            .WriteByte(1).WriteByte(1).WriteByte(1).WriteString("name").WriteByte(1).WriteUInt32(4).ToArray())!;
        var sample = Assert.Single(initial.Snapshot.ServiceSamples).Value;
        Assert.Equal(5u, sample.ActiveUsers);
        Assert.Equal(22u, sample.PeakUsers);
        Assert.Equal(123, sample.PeakAt?.ToUnixTimeSeconds());
        Assert.Null(sample.LastStopAt);
        var changed = state.DecodeUpdate(new PacketWriter(Msg.CT_SERVICECHANGE_ACK).WriteUInt32(key).WriteUInt32(1).ToArray())!;
        Assert.Equal(4u, initial.Snapshot.Services[new(key)].StatusCode);
        Assert.Equal(1u, changed.Snapshot.Services[new(key)].StatusCode);
        Assert.Empty(state.DecodeUpdate(new PacketWriter(Msg.CT_SERVICESTAT_ACK).WriteUInt32(0).ToArray())!.Snapshot.ServiceSamples);
    }

    [Fact]
    public void RejectsMalformedPayloads()
    {
        var state = new ControlProtocol();
        foreach (var writer in new[]
        {
            new PacketWriter(Msg.CT_GROUPLIST_ACK).WriteUInt32(1).WriteByte(1).WriteInt32(-1),
            new PacketWriter(Msg.CT_SERVICEAUTOSTART_ACK).WriteByte(0).WriteByte(1),
            new PacketWriter(Msg.CT_SERVICESTAT_ACK).WriteUInt32(1),
            new PacketWriter(Msg.CT_PLATFORM_ACK).WriteByte(1).WriteUInt32(1).WriteUInt32(1).WriteFloat(float.NaN),
            new PacketWriter(Msg.CT_GROUPLIST_ACK).WriteUInt32(2).WriteByte(1).WriteString("a").WriteByte(1).WriteString("b")
        })
            Assert.Throws<InvalidDataException>(() => state.DecodeUpdate(writer.ToArray()));
    }
}
