using TMap.Data;
using TMap.Protocol;
using TMap.Server.Map;
using Xunit;

namespace TMap.Server.Tests;

public class EntityMovementTests
{
    private static byte[] Move(byte kind) => new PacketWriter(Msg.CS_MONMOVE_REQ)
        .WriteUInt16(1).WriteUInt32(42).WriteByte(kind).WriteByte(1).WriteUInt16(0)
        .WriteFloat(40).WriteFloat(12).WriteFloat(36).WriteUInt16(8).WriteUInt16(100)
        .WriteByte(1).WriteByte(1).WriteByte(3).ToArray();

    [Theory]
    [InlineData(Monster.OtMon)]
    [InlineData(RecallMon.OtRecall)]
    [InlineData(RecallMon.OtCompanion)]
    [InlineData(RecallMon.OtSelf)]
    public async Task OnlyTheAuthorizedObjectMovesAndItsWireKindIsPreserved(byte kind)
    {
        var h = new MapTestHarness();
        var (owner, ownerClient) = await h.EnterAsync(1, 1, 1, x: 32, z: 32);
        var (host, hostClient) = await h.EnterAsync(2, 2, 2, "Host", x: 32, z: 32);
        var monster = new Monster
        {
            Id = 42, HostId = host.CharId, Channel = 1, PosX = 32, PosZ = 32,
            StartX = 32, StartZ = 32, Hp = 100, MaxHp = 100
        };
        h.State.AddMonster(monster);
        RecallMon Add(byte type, IDictionary<uint, RecallMon> list)
        {
            var obj = new RecallMon
            {
                Id = 42, ObjType = type, OwnerId = owner.CharId, Channel = 1, PosX = 32, PosZ = 32, Hp = 100
            };
            list.Add(obj.Id, obj);
            h.State.AddRecall(obj);
            return obj;
        }
        var summons = new[]
        {
            Add(RecallMon.OtRecall, owner.Char!.Recalls),
            Add(RecallMon.OtCompanion, owner.Char.CompanionObjs),
            Add(RecallMon.OtSelf, owner.Char.SelfObjs)
        };
        ownerClient.Clear();
        hostClient.Clear();
        var (sender, senderClient, other, otherClient) = kind == Monster.OtMon
            ? (host, hostClient, owner, ownerClient)
            : (owner, ownerClient, host, hostClient);

        await h.Service.DispatchClientAsync(other, Move(kind));
        sender.IsMain = false;
        await h.Service.DispatchClientAsync(sender, Move(kind));
        Assert.False(senderClient.Has(Msg.CS_MONMOVE_ACK));
        Assert.False(otherClient.Has(Msg.CS_MONMOVE_ACK));
        Assert.Equal((32f, 0f, 32f, 0), (monster.PosX, monster.PosY, monster.PosZ, (int)monster.Dir));
        Assert.All(summons, m => Assert.Equal((32f, 0f, 32f, 0), (m.PosX, m.PosY, m.PosZ, (int)m.Dir)));

        sender.IsMain = true;
        await h.Service.DispatchClientAsync(sender, Move(kind));

        var moved = (40f, 12f, 36f, 100);
        var still = (32f, 0f, 32f, 0);
        Assert.Equal(kind == Monster.OtMon ? moved : still, (monster.PosX, monster.PosY, monster.PosZ, (int)monster.Dir));
        foreach (var m in summons)
            Assert.Equal(m.ObjType == kind ? moved : still, (m.PosX, m.PosY, m.PosZ, (int)m.Dir));
        Assert.False(senderClient.Has(Msg.CS_MONMOVE_ACK));
        var ack = new PacketReader(Assert.Single(otherClient.WithId(Msg.CS_MONMOVE_ACK)));
        Assert.Equal(1, ack.ReadUInt16());
        Assert.Equal(42u, ack.ReadUInt32());
        Assert.Equal(kind, ack.ReadByte());
    }

    private static AiScript HostScript()
    {
        var script = new AiScript(1);
        script.Bind((byte)AiTrigger.Enter, 0, new AiBinding(new AiCommandTemplate(1, AiCommandKind.SetHost), 0, false));
        script.Bind((byte)AiTrigger.Leave, 0, new AiBinding(new AiCommandTemplate(2, AiCommandKind.ChkHost), 0, false));
        script.Bind((byte)AiTrigger.Defend, 0, new AiBinding(new AiCommandTemplate(3, AiCommandKind.ChgHost), 0, false));
        return script;
    }

    private static Monster IdleMonster() => new()
    {
        Id = 42, Channel = 1, PosX = 32, PosZ = 32, StartX = 32, StartZ = 32,
        Country = 3, Hp = 100, MaxHp = 100
    };

    private static byte HostFlag(byte[] packet)
    {
        var reader = new PacketReader(packet);
        Assert.Equal(42u, reader.ReadUInt32());
        return reader.ReadByte();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HostSelectionSkipsTheNearerSecondarySession(bool scripted)
    {
        var h = new MapTestHarness();
        var (near, secondary) = await h.EnterAsync(1, 1, 1, x: 32, z: 32);
        var (far, primary) = await h.EnterAsync(2, 2, 2, "Primary", x: 48, z: 32);
        near.IsMain = false;
        near.Char!.CanHost = far.Char!.CanHost = true;
        h.Service.NowMs = 100;
        near.Char.LastMoveMs = far.Char.LastMoveMs = 100;
        var monster = IdleMonster();
        if (scripted) monster.Ai = HostScript();
        else monster.Aggressive = true;
        primary.Clear();
        secondary.Clear();

        h.Service.SpawnMonster(monster);
        if (!scripted) h.Service.RunMonsterAI(100);

        Assert.Equal(far.CharId, monster.HostId);
        Assert.True(h.State.CanDriveMonster(far, monster));
        Assert.False(h.State.CanDriveMonster(near, monster));
        Assert.Equal(1, HostFlag(Assert.Single(primary.WithId(Msg.CS_MONHOST_ACK))));
        Assert.All(secondary.WithId(Msg.CS_MONHOST_ACK), packet => Assert.Equal(0, HostFlag(packet)));
        await h.Service.DispatchClientAsync(near, Move(Monster.OtMon));
        Assert.Equal(32f, monster.PosX);
    }

    [Theory]
    [InlineData(AiTrigger.Enter)]
    [InlineData(AiTrigger.Leave)]
    [InlineData(AiTrigger.Defend)]
    public async Task SameCharacterNeedsAFreshAiAssignmentBeforeMovingTheMonster(AiTrigger trigger)
    {
        var h = new MapTestHarness();
        var (old, _) = await h.EnterAsync(1, 1, 1, x: 32, z: 32);
        var monster = IdleMonster();
        monster.HostId = old.CharId;
        h.State.AddMonster(monster);
        Assert.True(h.State.CanDriveMonster(old, monster));

        // Replace the session while the monster still remembers the previous host number.
        h.State.Remove(old);
        var (current, client) = await h.EnterAsync(1, 1, 2, x: 32, z: 32);
        current.Char!.CanHost = true;
        current.Char.Country = 1;
        Assert.False(h.State.CanDriveMonster(current, monster));
        await h.Service.DispatchClientAsync(current, Move(Monster.OtMon));
        Assert.Equal(32f, monster.PosX);
        client.Clear();

        monster.Ai = HostScript();
        h.Service.OnAiEvent(monster, trigger, 0, current.CharId, current.CharId, 1);

        Assert.Equal(1, HostFlag(Assert.Single(client.WithId(Msg.CS_MONHOST_ACK))));
        Assert.False(h.State.CanDriveMonster(old, monster));
        Assert.True(h.State.CanDriveMonster(current, monster));
        await h.Service.DispatchClientAsync(current, Move(Monster.OtMon));
        Assert.Equal((40f, 12f, 36f), (monster.PosX, monster.PosY, monster.PosZ));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingResetHomeAppliesOnlyToTheOccurrenceThatLostItsHost(bool respawn)
    {
        var templates = new TemplateStore();
        templates.MonsterTemplates[500] = new MonsterTemplate(500, 5, 900);
        templates.MonAttrs[TemplateStore.MonAttrKey(900, 5)] = new MonAttrRow(900, 5, 200, 50, 0);
        templates.MonsterSpawns.Add(new MonsterSpawnDef(
            new MonSpawnRow(Id: 7, MapId: 0, PosX: 100, PosY: 0, PosZ: 100, Dir: 0, Country: 0,
                Count: 1, Range: 0, Prob: 100, Region: 7, Delay: 0, Event: 0, Area: 3),
            new List<MapMonRow> { new(SpawnId: 7, MonId: 500, Leader: 0, Essential: 0, Prob: 100) }));
        var h = new MapTestHarness(templates);
        h.Service.SpawnRng = new Random(1);
        var (host, _) = await h.EnterAsync(1, 1, 1, x: 140, z: 100);
        h.Service.InitMonsterSpawns();
        h.Service.RunMonsterRegen(0);
        var monster = Assert.Single(h.State.AllMonsters());
        monster.Ai = HostScript();
        monster.HostId = host.CharId;
        h.State.MoveMonster(monster, 140, 100); // Beyond the half-cell reset threshold.
        h.Service.OnClientDisconnect(host);
        Assert.Equal(0u, monster.HostId);
        Assert.Equal(140f, monster.PosX);

        if (respawn)
        {
            var original = monster.Entity.Id;
            h.State.RemoveMonster(monster);
            h.State.AddMonster(monster);
            Assert.NotEqual(original, monster.Entity.Id);
        }
        await h.Service.OnTimerAsync();

        Assert.Equal(respawn ? 140f : 100f, monster.PosX);
    }
}
