using TMap.Data;
using TMap.Protocol;
using TMap.Server.Map;
using Xunit;

namespace TMap.Server.Tests;

public class MonsterControlTests
{
    private static Monster Hosted(uint id) => new()
    {
        Id = id, HostId = 1, ChartId = 500, Level = 5, Hp = 80, MaxHp = 100, Channel = 1,
        PosX = 32, PosZ = 32, StartX = 32, StartZ = 32
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconnectedClientNeedsNewDelegationForAttackAndAnimation(bool reassign)
    {
        var h = new MapTestHarness(MapTestHarness.WithMonsterMelee());
        var (old, _) = await h.EnterAsync(1, 1, 1, x: 32, z: 32);
        var (_, viewer) = await h.EnterAsync(2, 2, 2, "Viewer", x: 32, z: 32);
        var m = Hosted(42);
        m.Mode = 1;
        m.TargetId = 2;
        m.TargetType = 1;
        h.Service.SpawnMonster(m);
        h.State.Remove(old);
        var (current, client) = await h.EnterAsync(1, 1, 3, x: 32, z: 32);
        if (reassign) m.HostId = current.CharId;
        client.Clear();
        viewer.Clear();

        h.Service.RunMonsterAI(1000);
        await h.Service.DispatchClientAsync(current, MapTestHarness.SkillUseReq(m.Id,
            MapTestHarness.MonsterMelee, Monster.OtMon, targets: [(2u, (byte)1)]));

        Assert.Equal(reassign, client.Has(Msg.CS_MONATTACK_ACK));
        Assert.False(viewer.Has(Msg.CS_MONATTACK_ACK));
        Assert.Equal(reassign, viewer.Has(Msg.CS_SKILLUSE_ACK));
        Assert.Equal(reassign, client.Has(Msg.CS_SKILLUSE_ACK));
    }

    [Fact]
    public async Task WorldCreditDoesNotFollowAReusedHostNumber()
    {
        var h = new MapTestHarness();
        var (old, _) = await h.EnterAsync(1, 1, 1, x: 32, z: 32);
        var m = Hosted(42);
        h.Service.SpawnMonster(m);
        h.State.Remove(old);
        var (current, _) = await h.EnterAsync(1, 1, 3, x: 32, z: 32);
        var credit = new PacketWriter(Msg.MW_GETBLOOD_REQ).WriteUInt32(current.CharId)
            .WriteUInt32(current.Key).WriteUInt32(m.Id).WriteByte(Monster.OtMon).WriteByte(38).WriteUInt32(10).ToArray();

        await h.Service.DispatchWorldAsync(credit);
        Assert.Equal(80u, m.Hp);
        m.HostId = current.CharId;
        await h.Service.DispatchWorldAsync(credit);
        Assert.Equal(90u, m.Hp);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BatchDoesNotAnnounceMovementAfterImmediateScriptedRemoval(bool includeSurvivor)
    {
        var t = new TemplateStore();
        // A non-zero spawn delay makes the scripted Leave go through AT_DELETE and OS_DISAPPEAR.
        t.MonsterSpawns.Add(new MonsterSpawnDef(
            new MonSpawnRow(7, 0, 32, 0, 32, 0, 0, 1, 0, 100, 7, 2000, 0), []));
        var h = new MapTestHarness(t);
        var (s, _) = await h.EnterAsync(1, 1, 1, x: 32, z: 32);
        var (_, viewer) = await h.EnterAsync(2, 2, 2, "Viewer", x: 32, z: 32);
        var m = Hosted(Monster.MakeId(7, 1, 0));
        m.StartX = 3033;
        m.Ai = new AiScript(1);
        m.Ai.Bind((byte)AiTrigger.Dead, 0, new AiBinding(new AiCommandTemplate(1, AiCommandKind.Leave), 0, false));
        h.Service.SpawnMonster(m);
        h.Service.SpawnMonster(Hosted(77));
        var w = new PacketWriter(Msg.CS_MONMOVE_REQ).WriteUInt16((ushort)(includeSurvivor ? 3 : 2));
        void Add(uint id, float x) => w.WriteUInt32(id).WriteByte(Monster.OtMon).WriteByte(1).WriteUInt16(0)
            .WriteFloat(x).WriteFloat(0).WriteFloat(32).WriteUInt16(0).WriteUInt16(0)
            .WriteByte(1).WriteByte(1).WriteByte(3);
        Add(m.Id, 34); // still inside the leash
        Add(m.Id, 32); // past MaxRoamRange
        if (includeSurvivor) Add(77, 36);
        viewer.Clear();

        await h.Service.DispatchClientAsync(s, w.ToArray());

        Assert.Null(h.State.FindMonster(m.Id));
        Assert.Single(viewer.WithId(Msg.CS_DELMON_ACK));
        if (includeSurvivor)
        {
            var r = new PacketReader(Assert.Single(viewer.WithId(Msg.CS_MONMOVE_ACK)));
            Assert.Equal(1, r.ReadUInt16());
            Assert.Equal(77u, r.ReadUInt32());
        }
        else Assert.False(viewer.Has(Msg.CS_MONMOVE_ACK));
    }
}
