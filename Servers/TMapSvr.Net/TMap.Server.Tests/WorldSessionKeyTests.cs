using TMap.Protocol;
using TMap.Server.Map;
using Xunit;

namespace TMap.Server.Tests;

public class WorldSessionKeyTests
{
    private const uint CharacterId = 42;
    // The low words match so a truncated comparison cannot accidentally pass the tests.
    private const uint PreviousKey = 0x0001_002A;
    private const uint CurrentKey = 0x0002_002A;

    [Theory]
    [InlineData(Msg.MW_CHARDATA_REQ, false)]
    [InlineData(Msg.MW_CHARDATA_REQ, true)]
    [InlineData(Msg.MW_CHECKMAIN_REQ, false)]
    [InlineData(Msg.MW_CHECKMAIN_REQ, true)]
    [InlineData(Msg.MW_CLOSECHAR_REQ, false)]
    [InlineData(Msg.MW_CLOSECHAR_REQ, true)]
    public async Task OnlyTheCurrentKeyCanReadPromoteOrCloseTheReconnectedCharacter(ushort request, bool delayed)
    {
        var h = new MapTestHarness();
        await h.Service.OnWorldConnectedAsync();
        var (old, _) = await h.EnterAsync(CharacterId, 1, PreviousKey);
        await h.Service.OnClientDisconnectAsync(old);
        var (current, client) = await h.EnterAsync(CharacterId, 1, CurrentKey);
        Assert.NotEqual(old.SessionId, current.SessionId);
        Assert.True(current.IsMain);
        // Model the phase before the current connection has been confirmed as the main one.
        if (request == Msg.MW_CHECKMAIN_REQ) current.IsMain = false;
        var placement = current.Entity.Current;
        Assert.NotNull(placement);
        h.World.Clear();
        client.Clear();

        uint key = delayed ? PreviousKey : CurrentKey;
        byte[] packet = request switch
        {
            Msg.MW_CHARDATA_REQ => MapTestHarness.CharDataReq(CharacterId, key),
            Msg.MW_CHECKMAIN_REQ => MapTestHarness.CheckMainReq(CharacterId, key, 1, 0, 3663, 0, 557),
            Msg.MW_CLOSECHAR_REQ => new PacketWriter(request).WriteUInt32(CharacterId).WriteUInt32(key).ToArray(),
            _ => throw new ArgumentOutOfRangeException(nameof(request))
        };
        await h.Service.DispatchWorldAsync(packet);

        Assert.Equal(!delayed && request == Msg.MW_CLOSECHAR_REQ, client.Closed);
        Assert.Equal(!delayed || request != Msg.MW_CHECKMAIN_REQ, current.IsMain);
        Assert.Empty(client.Sent);
        if (!client.Closed)
        {
            Assert.Same(current, h.State.FindByChar(CharacterId));
            Assert.Equal(EnterState.InGame, current.State);
            Assert.Equal(placement, current.Entity.Current);
            Assert.Equal(CurrentKey, current.Key);
        }

        if (delayed || request == Msg.MW_CLOSECHAR_REQ)
        {
            Assert.Empty(h.World.Sent);
            return;
        }
        var ack = new PacketReader(Assert.Single(h.World.Sent));
        Assert.Equal(request == Msg.MW_CHARDATA_REQ ? Msg.MW_CHARDATA_ACK : Msg.MW_CHECKMAIN_ACK, ack.Id);
        Assert.Equal(CharacterId, ack.ReadUInt32());
        Assert.Equal(CurrentKey, ack.ReadUInt32());
        if (request == Msg.MW_CHARDATA_REQ)
        {
            Assert.Equal(current.Char!.StartAct, ack.ReadByte());
            Assert.Equal(current.Char.Level, ack.ReadByte());
        }
    }

    [Fact]
    public async Task OnlyTheCurrentWorldHandshakeCanFinishRestoringALiveSession()
    {
        var h = new MapTestHarness();
        await h.Service.OnWorldConnectedAsync();
        var (s, client) = await h.EnterAsync(CharacterId, 1, CurrentKey, "Live", x: 127, z: 32);
        var placement = Assert.IsType<FourOpen.Game.EntityHandle>(s.Entity.Current);
        var session = s.SessionId;
        h.Service.OnWorldDisconnect();
        await h.Service.OnWorldConnectedAsync();
        Assert.True(s.RestoringWorld);
        h.World.Clear();
        client.Clear();

        await h.Service.DispatchWorldAsync(MapTestHarness.EnterSvrReq(CharacterId, PreviousKey));
        await h.Service.DispatchWorldAsync(MapTestHarness.CharInfoReq(CharacterId, PreviousKey));
        await h.Service.DispatchWorldAsync(MapTestHarness.RouteReq(CharacterId, PreviousKey, 1, 0, 96, 0, 32));
        await h.Service.DispatchWorldAsync(MapTestHarness.EnterCharReq(CharacterId, PreviousKey, "Old", 0, 96, 0, 32));
        await h.Service.DispatchWorldAsync(MapTestHarness.ConResultReq(CharacterId, PreviousKey, ConnectResult.Internal));
        Assert.True(s.RestoringWorld);
        Assert.False(client.Closed);
        Assert.Empty(client.Sent);
        Assert.Empty(h.World.Sent);

        await h.Service.DispatchWorldAsync(MapTestHarness.EnterSvrReq(CharacterId, CurrentKey));
        await h.Service.DispatchWorldAsync(MapTestHarness.CharInfoReq(CharacterId, CurrentKey));
        await h.Service.DispatchWorldAsync(MapTestHarness.RouteReq(CharacterId, CurrentKey, 1, 0, 96, 0, 32));
        await h.Service.DispatchWorldAsync(MapTestHarness.EnterCharReq(CharacterId, CurrentKey, "Old", 0, 96, 0, 32));
        await h.Service.DispatchWorldAsync(MapTestHarness.CheckMainReq(CharacterId, CurrentKey, 1, 0, 96, 0, 32));
        await h.Service.DispatchWorldAsync(MapTestHarness.ConResultReq(CharacterId, CurrentKey, ConnectResult.Success));

        Assert.False(s.RestoringWorld);
        Assert.Equal(EnterState.InGame, s.State);
        Assert.Equal(session, s.SessionId);
        Assert.Same(placement, s.Entity.Current);
        Assert.Equal(("Live", 127f, 32f), (s.Char!.Name, s.Char.PosX, s.Char.PosZ));
        Assert.False(client.Closed);
        Assert.Empty(client.Sent);
        Assert.Equal(new[] { Msg.MW_ENTERSVR_ACK, Msg.MW_ROUTE_ACK, Msg.MW_ENTERCHAR_ACK, Msg.MW_CHECKMAIN_ACK },
            h.World.Sent.Select(packet => PacketHeader.ReadId(packet)));
    }

    [Fact]
    public async Task TerminateCarriesAnOperationalKeyThatCannotSelectAPlayer()
    {
        var h = new MapTestHarness();
        var (player, client) = await h.EnterAsync(CharacterId, 1, CurrentKey);
        h.World.Clear();
        client.Clear();

        // TWorldSvr/SSSender.cpp and TMapSvr/SSHandler.cpp define only one DWORD, dwKey.
        var packet = new PacketWriter(Msg.MW_TERMINATE_REQ).WriteUInt32(CharacterId).ToArray();
        await h.Service.DispatchWorldAsync(packet);

        Assert.False(client.Closed);
        Assert.Same(player, h.State.FindByChar(CharacterId));
        Assert.Equal(EnterState.InGame, player.State);
        Assert.True(player.IsMain);
        Assert.Empty(client.Sent);
        Assert.Empty(h.World.Sent);
    }
}
