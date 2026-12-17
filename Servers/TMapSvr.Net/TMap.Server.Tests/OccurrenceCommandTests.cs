using TMap.Data;
using TMap.Protocol;
using TMap.Server.Map;
using Xunit;

namespace TMap.Server.Tests;

public class OccurrenceCommandTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RepeatedDisconnectCannotCloseTheNewCharacterOrToggleItsSwitch(bool reconnect)
    {
        var t = new TemplateStore();
        t.Switches.Add(new SwitchDef(42, 0, 32, 0, 32, 0, 0, 0, 0));
        var h = new MapTestHarness(t);
        h.Service.InitSwitches();
        await h.Service.OnWorldConnectedAsync();
        var (old, _) = await h.EnterAsync(1, 1, 1, x: 32, z: 32);
        var (_, viewer) = await h.EnterAsync(2, 2, 2, "Witness", x: 32, z: 32);
        h.World.Clear();
        await h.Service.OnClientDisconnectAsync(old);
        Assert.True(h.World.Has(Msg.MW_CLOSECHAR_ACK));
        var current = reconnect ? (await h.EnterAsync(1, 1, 3, x: 32, z: 32)).session : null;
        h.World.Clear();
        viewer.Clear();

        var toggle = new PacketWriter(Msg.CS_SWITCHCHANGE_REQ).WriteUInt32(42).ToArray();
        await h.Service.DispatchClientAsync(old, toggle);
        await h.Service.OnClientDisconnectAsync(old);

        Assert.Same(current, h.State.FindByChar(1));
        Assert.False(h.World.Has(Msg.MW_CLOSECHAR_ACK));
        Assert.False(h.State.FindSwitch(1, 0, 42)!.Opened);
        Assert.Empty(viewer.Sent);
        if (current is not null)
        {
            await h.Service.DispatchClientAsync(current, toggle);
            Assert.True(h.State.FindSwitch(1, 0, 42)!.Opened);
            Assert.True(viewer.Has(Msg.CS_SWITCHCHANGE_ACK));
        }
    }

    [Fact]
    public async Task ReadyCannotReinsertAnUnregisteredSession()
    {
        var h = new MapTestHarness();
        var (old, _) = await h.EnterAsync(1, 1, 1);
        var (witness, channel) = await h.EnterAsync(2, 2, 2, "Witness");
        old.State = EnterState.Granted;
        h.State.Remove(old);
        channel.Clear();

        await h.Service.DispatchClientAsync(old, MapTestHarness.ConReady());

        Assert.Null(h.State.FindByChar(1));
        Assert.Null(old.Entity.Current);
        Assert.Empty(h.State.Neighbors(witness));
        Assert.False(channel.Has(Msg.CS_ENTER_ACK));
    }

    [Theory]
    [InlineData(Msg.CS_MOVE_REQ)]
    [InlineData(Msg.CS_JUMP_REQ)]
    [InlineData(Msg.CS_BLOCK_REQ)]
    public async Task MovementCannotMutateAShadowOrAPreviousSession(ushort message)
    {
        var h = new MapTestHarness();
        var (old, _) = await h.EnterAsync(1, 1, 1, x: 32, z: 32);
        var (_, witness) = await h.EnterAsync(2, 2, 2, "Witness", x: 32, z: 32);
        var request = message switch
        {
            Msg.CS_MOVE_REQ => MapTestHarness.MoveReq(0, 40, 4, 36, 90, 2),
            Msg.CS_JUMP_REQ => MapTestHarness.JumpReq(1, 1, 0, 40, 4, 36, dir: 90),
            _ => MapTestHarness.BlockReq(1, 1, 0, 40, 4, 36, dir: 90, block: 1)
        };
        var ch = old.Char!;
        var before = (ch.PosX, ch.PosY, ch.PosZ, ch.Dir, ch.Block);

        old.IsMain = false;
        witness.Clear();
        await h.Service.DispatchClientAsync(old, request);
        Assert.Equal(before, (ch.PosX, ch.PosY, ch.PosZ, ch.Dir, ch.Block));
        Assert.Empty(witness.Sent);

        old.IsMain = true;
        h.State.Remove(old);
        var (current, _) = await h.EnterAsync(1, 1, 7, x: 32, z: 32);
        witness.Clear();
        await h.Service.DispatchClientAsync(old, request);
        Assert.Equal(before, (ch.PosX, ch.PosY, ch.PosZ, ch.Dir, ch.Block));
        Assert.Empty(witness.Sent);
        await h.Service.DispatchClientAsync(current, request);
        Assert.Equal(40f, current.Char!.PosX);
        Assert.NotEmpty(witness.Sent);
    }

    [Fact]
    public async Task AnOldSwitchTimerCannotToggleTheReplacementOrItsGate()
    {
        var store = new TemplateStore();
        store.Switches.Add(new SwitchDef(42, 0, 32, 0, 32, 0, 0, 0, 500));
        store.Gates.Add(new GateDef(42, 42, 0, 0, 32, 0, 32));
        var h = new MapTestHarness(store);
        h.Service.InitSwitches();
        var (s, client) = await h.EnterAsync(1, 1, 1, x: 32, z: 32);
        var first = h.State.FindSwitch(1, 0, 42)!;
        Assert.True(h.Service.ChangeSwitchPlayer(s, s.Char!, 42));
        Assert.True(first.Opened);

        h.Service.InitSwitches();
        var replacement = h.State.FindSwitch(1, 0, 42)!;
        var gate = h.State.FindGate(1, 0, 42)!;
        Assert.NotSame(first, replacement);
        Assert.Null(first.Entity.Current);
        Assert.Same(replacement, Assert.Single(gate.Switches));
        Assert.Same(gate, Assert.Single(replacement.Gates));
        Assert.False(replacement.Opened);
        Assert.False(gate.Opened);
        client.Clear();
        h.Service.RunSwitchReverts(h.Service.NowMs + 500);

        Assert.False(replacement.Opened);
        Assert.False(gate.Opened);
        Assert.Empty(client.Sent);
        Assert.True(h.Service.ChangeSwitchPlayer(s, s.Char!, 42));
        Assert.True(gate.Opened);
        h.Service.RunSwitchReverts(h.Service.NowMs + 500);
        Assert.False(gate.Opened);
        Assert.False(replacement.Opened);
    }

    [Fact]
    public async Task ReplacingTheFirstLinkedGatePreservesTheOrderOfGatePackets()
    {
        var t = new TemplateStore();
        t.Switches.Add(new SwitchDef(42, 0, 32, 0, 32, 0, 0, 0, 0));
        foreach (var id in new uint[] { 9, 2, 5 }) t.Gates.Add(new GateDef(id, 42, 0, 0, 32, 0, 32));
        var h = new MapTestHarness(t);
        h.Service.InitSwitches();
        var (_, client) = await h.EnterAsync(1, 1, 1, x: 32, z: 32);
        h.State.AddGate(new MapGate { GateId = 9, SwitchId = 42, Channel = 1, PosX = 32, PosZ = 32 });
        client.Clear();

        Assert.True(h.Service.ChangeSwitchModule(1, 0, 42, 1));

        Assert.Equal(new uint[] { 9, 2, 5 },
            client.WithId(Msg.CS_GATECHANGE_ACK).Select(bytes => new PacketReader(bytes).ReadUInt32()));
    }

    [Fact]
    public void ReplacingAGateUpdatesBothEndsOfTheLinkAndItsCell()
    {
        var h = new MapTestHarness();
        var sw = new MapSwitch { SwitchId = 42, Channel = 1 };
        var old = new MapGate { GateId = 5, SwitchId = 42, Channel = 1 };
        var replacement = new MapGate { GateId = 5, SwitchId = 42, Channel = 1, PosX = 512 };
        h.State.AddSwitch(sw);
        h.State.AddGate(old);
        old.Switches.Add(sw);
        sw.Gates.Add(old);
        h.State.AddGate(replacement);

        Assert.Null(old.Entity.Current);
        Assert.Empty(old.Switches);
        Assert.Same(sw, Assert.Single(replacement.Switches));
        Assert.Same(replacement, Assert.Single(sw.Gates));
        Assert.True(h.Service.ChangeSwitchModule(1, 0, 42, 1));
        Assert.True(replacement.Opened);
        Assert.False(old.Opened);
        var observer = new ClientSession(new FakeClientChannel()) { CharId = 1, Channel = 1, Char = new Character { CharId = 1 } };
        h.State.Register(observer);
        h.State.EnterWorld(observer);
        Assert.Empty(observer.Grid!.GatesInView(0));
        Assert.Same(replacement, Assert.Single(observer.Grid.GatesInView(MapGrid.KeyOf(512, 0))));
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("deleting")]
    [InlineData("wrong map")]
    public async Task InactiveSummonCannotMoveBeforeItsRemovalIsProcessed(string reason)
    {
        var h = new MapTestHarness();
        var (s, _) = await h.EnterAsync(1, 1, 1, x: 32, z: 32);
        var (_, witness) = await h.EnterAsync(2, 2, 2, "Witness", x: 32, z: 32);
        var m = new RecallMon { Id = 42, OwnerId = 1, Channel = 1, Hp = 100, PosX = 32, PosZ = 32 };
        s.Char!.Recalls.Add(m.Id, m);
        h.State.AddRecall(m);
        h.Service.NowMs = 1000;
        if (reason == "expired") m.DurationMs = 1000;
        if (reason == "deleting") m.DeleteAsked = true;
        if (reason == "wrong map") m.MapId = 3;
        var request = new PacketWriter(Msg.CS_MONMOVE_REQ)
            .WriteUInt16(1).WriteUInt32(m.Id).WriteByte(m.ObjType).WriteByte(1).WriteUInt16(0)
            .WriteFloat(224).WriteFloat(8).WriteFloat(32).WriteUInt16(0).WriteUInt16(42)
            .WriteByte(1).WriteByte(1).WriteByte(3);
        witness.Clear();

        await h.Service.DispatchClientAsync(s, request.ToArray());

        Assert.Equal((32f, 0f, 32f, 0), (m.PosX, m.PosY, m.PosZ, (int)m.Dir));
        Assert.Empty(witness.Sent);
        h.State.RemoveRecall(m);
        Assert.Empty(h.State.RecallsInView(s));
    }
}
