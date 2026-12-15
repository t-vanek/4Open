using TMap.Protocol;
using TMap.Server.Map;
using Xunit;

namespace TMap.Server.Tests;

public class WorldRecoveryTests
{
    [Fact]
    public async Task RejoinAnnouncesLiveMainOnceAndKeepsThePlayersLiveState()
    {
        var h = new MapTestHarness();
        await h.Service.OnWorldConnectedAsync();
        var (s, client) = await h.EnterAsync(42, 3, 17);
        var (other, _) = await h.EnterAsync(43, 4, 18);
        other.IsMain = false;
        h.World.Clear();
        client.Clear();
        h.Service.OnWorldDisconnect();
        await h.Service.OnWorldConnectedAsync();
        await h.Service.OnWorldConnectedAsync();
        Assert.Equal(Msg.MW_CONNECT_ACK, PacketHeader.ReadId(h.World.Sent[0]));
        Assert.Equal(42u, new PacketReader(Assert.Single(h.World.WithId(Msg.MW_ADDCHAR_ACK))).ReadUInt32());
        await h.Service.DispatchWorldAsync(MapTestHarness.EnterSvrReq(42,17));
        await h.Service.DispatchWorldAsync(MapTestHarness.CharInfoReq(42,17));
        await h.Service.DispatchWorldAsync(MapTestHarness.RouteReq(42,17,1,0,1,0,2));
        s.Char!.PosX = 3710;
        await h.Service.DispatchWorldAsync(MapTestHarness.EnterCharReq(42,17,"Earlier",0,1,0,2));
        await h.Service.DispatchWorldAsync(MapTestHarness.CheckMainReq(42,17,1,0,1,0,2));
        await h.Service.DispatchWorldAsync(MapTestHarness.ConResultReq(42,17,ConnectResult.Success));
        Assert.Equal(3710f,s.Char.PosX);
        Assert.Equal("Hero",s.Char.Name);
        Assert.True(h.World.Has(Msg.MW_ENTERCHAR_ACK));
        Assert.False(client.Has(Msg.CS_CONNECT_ACK));
        Assert.False(client.Has(Msg.CS_CHARINFO_ACK));
        Assert.Equal(EnterState.InGame,s.State);
        Assert.False(client.Closed);
    }
}
