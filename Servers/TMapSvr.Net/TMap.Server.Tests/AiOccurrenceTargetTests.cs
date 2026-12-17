using FourOpen.Game;
using TMap.Data;
using TMap.Protocol;
using TMap.Server.Map;
using Xunit;

namespace TMap.Server.Tests;

public class AiOccurrenceTargetTests
{
    private const byte Player = 1;
    private const uint TargetNumber = 2;
    private readonly MapTestHarness _h = new(MapTestHarness.WithMonsterMelee());

    private async Task<(ClientSession Host, FakeClientChannel Client)> EnterHost()
    {
        _h.Service.CombatRng = new Random(1);
        return await _h.EnterAsync(1, 1, 1, "Host", x: 100, z: 100);
    }

    private async Task<ClientSession> EnterVictim(uint key)
    {
        var (session, _) = await _h.EnterAsync(TargetNumber, 2, key, "Victim", x: 105, z: 100);
        Assert.True(session.Char!.Hp > 0);
        return session;
    }

    private (Monster Monster, EntityHandle Placement, uint HostKey) ScheduleAttack(byte targetType)
    {
        var script = new AiScript(1);
        script.Bind((byte)AiTrigger.Defend, 0, new AiBinding(new AiCommandTemplate(1, AiCommandKind.Attack), 500, false));
        var monster = new Monster
        {
            Id = 0x50001, ChartId = 500, Level = 5, Hp = 100, MaxHp = 100, PosX = 100, PosZ = 100,
            Channel = 1, Mode = 1, HostId = 1, TargetId = TargetNumber, TargetType = targetType, Ai = script
        };
        _h.Service.SpawnMonster(monster);
        _h.Service.OnAiEvent(monster, AiTrigger.Defend, eventHost: 1, rhId: TargetNumber, rhType: targetType);
        _h.Service.RunScheduledAi(499);
        Assert.Equal(1, _h.Service.PendingAiCount);
        return (monster, Assert.IsType<EntityHandle>(monster.Entity.Current), monster.HostKey);
    }

    private void CheckAttack(FakeClientChannel client, (Monster Monster, EntityHandle Placement, uint HostKey) pending,
        bool expected)
    {
        var (monster, placement, hostKey) = pending;
        Assert.True(_h.State.IsCurrent(placement));
        Assert.Equal(hostKey, monster.HostKey);
        Assert.Equal(1u, monster.HostId);
        Assert.Equal(TargetNumber, monster.TargetId);
        Assert.False(client.Has(Msg.CS_MONATTACK_ACK));

        _h.Service.RunScheduledAi(500);

        Assert.Equal(0, _h.Service.PendingAiCount);
        // AC_ATTACK instructs the host to swing. Damage is resolved separately after CS_DEFEND_REQ.
        if (!expected)
        {
            Assert.False(client.Has(Msg.CS_MONATTACK_ACK));
            Assert.Equal(0, monster.AtkNextMs);
            return;
        }
        var ack = new PacketReader(Assert.Single(client.WithId(Msg.CS_MONATTACK_ACK)));
        Assert.Equal(monster.Id, ack.ReadUInt32());
        Assert.Equal(TargetNumber, ack.ReadUInt32());
        Assert.Equal(Monster.OtMon, ack.ReadByte());
        Assert.Equal(monster.TargetType, ack.ReadByte());
        Assert.Equal(MapTestHarness.MonsterMelee, ack.ReadUInt16());
        Assert.True(monster.AtkNextMs > 0);
    }

    public enum PlayerChange { None, Relog, Teleport }

    [Theory]
    [InlineData(PlayerChange.None)]
    [InlineData(PlayerChange.Relog)]
    [InlineData(PlayerChange.Teleport)]
    public async Task AttackIsBoundToTheOriginalPlayerPlacement(PlayerChange change)
    {
        var (_, client) = await EnterHost();
        var victim = await EnterVictim(2);
        var original = Assert.IsType<EntityHandle>(victim.Entity.Current);
        var pending = ScheduleAttack(Player);

        if (change == PlayerChange.Relog)
        {
            _h.Service.OnClientDisconnect(victim);
            victim = await EnterVictim(22);
            Assert.NotEqual(original.Id, victim.Entity.Id);
        }
        else if (change == PlayerChange.Teleport)
        {
            var start = new PacketWriter(Msg.MW_STARTTELEPORT_REQ)
                .WriteUInt32(victim.CharId).WriteUInt32(victim.Key).WriteByte(victim.Channel)
                .WriteUInt16(0).WriteFloat(105).WriteFloat(0).WriteFloat(100);
            await _h.Service.DispatchWorldAsync(start.ToArray());
            await _h.FinishTeleportAsync(victim);
            Assert.Equal(original.Id, victim.Entity.Id);
        }

        Assert.Equal(EnterState.InGame, victim.State);
        Assert.Equal(change == PlayerChange.None, _h.State.IsCurrent(original));
        CheckAttack(client, pending, expected: change == PlayerChange.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AttackIsBoundToTheOriginalSummonOccurrence(bool replace)
    {
        var (host, client) = await EnterHost();
        RecallMon Spawn()
        {
            var summon = new RecallMon
            {
                Id = TargetNumber, OwnerId = host.CharId, ObjType = RecallMon.OtRecall,
                Channel = 1, PosX = 105, PosZ = 100, MaxHp = 100, Hp = 100
            };
            host.Char!.Recalls.Add(summon.Id, summon);
            _h.State.AddRecall(summon);
            return summon;
        }

        var original = Spawn();
        var handle = Assert.IsType<EntityHandle>(original.Entity.Current);
        var pending = ScheduleAttack(original.ObjType);
        if (replace)
        {
            _h.State.RemoveRecall(original);
            host.Char!.Recalls.Remove(original.Id);
            var current = Spawn();
            Assert.NotEqual(handle.Id, current.Entity.Id);
            Assert.Same(current, _h.State.FindRecall(original.ObjType, original.Id));
        }
        Assert.Equal(!replace, _h.State.IsCurrent(handle));
        CheckAttack(client, pending, expected: !replace);
    }
}
