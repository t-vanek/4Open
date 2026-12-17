using FourOpen.Game;
using TMap.Data;
using TMap.Protocol;
using TMap.Server.Map;
using Xunit;

namespace TMap.Server.Tests;

public class MapEntityLifecycleTests
{
    private static ClientSession Enter(MapState state, uint id, float x = 32)
    {
        var player = new ClientSession(new FakeClientChannel())
        {
            CharId = id, Channel = 1, State = EnterState.InGame, IsMain = true,
            Char = new Character { CharId = id, PosX = x, PosZ = 32 }
        };
        state.Register(player);
        state.EnterWorld(player);
        return player;
    }

    private static Monster Mob(float x = 32) =>
        new() { Id = 42, Channel = 1, PosX = x, PosZ = 32, Hp = 100, MaxHp = 100 };

    private static RecallMon Summon(byte kind = RecallMon.OtRecall, float x = 32) =>
        new() { OwnerId = 1, Id = 42, ObjType = kind, Channel = 1, PosX = x, PosZ = 32, Hp = 100 };

    [Fact]
    public void LateDisconnectDoesNotRemoveTheReconnectedPlayerFromTheCell()
    {
        var state = new MapState();
        var witness = Enter(state, 1);
        var old = Enter(state, 42);
        var current = Enter(state, 42);

        state.Remove(old);

        Assert.Same(current, state.FindByChar(42));
        Assert.Same(current, Assert.Single(state.Neighbors(witness)));
    }

    [Fact]
    public void LateMonsterRemovalKeepsBothTheLookupAndTheVisibleRespawn()
    {
        var state = new MapState();
        var witness = Enter(state, 1);
        var old = Mob();
        var current = Mob();
        state.AddMonster(old);
        state.AddMonster(current);

        state.RemoveMonster(old);

        Assert.Same(current, state.FindMonster(42));
        Assert.Same(current, Assert.Single(state.MonstersInView(witness)));
    }

    [Fact]
    public async Task LateDespawnDoesNotAnnounceRemovalOfTheRespawnToObservers()
    {
        var h = new MapTestHarness();
        var (_, client) = await h.EnterAsync(1, 1, 1, x: 32, z: 32);
        var old = Mob();
        var current = Mob();
        h.Service.SpawnMonster(old);
        h.Service.DespawnMonster(old);
        Assert.True(client.Has(Msg.CS_DELMON_ACK));
        h.Service.SpawnMonster(current);
        client.Clear();

        h.Service.DespawnMonster(old);

        Assert.False(client.Has(Msg.CS_DELMON_ACK));
        Assert.Same(current, h.State.FindMonster(42));
    }

    [Theory]
    [InlineData(RecallMon.OtRecall)]
    [InlineData(RecallMon.OtCompanion)]
    [InlineData(RecallMon.OtSelf)]
    public void LateSummonRemovalCannotEraseItsReplacement(byte kind)
    {
        var state = new MapState();
        var witness = Enter(state, 1);
        var old = Summon(kind);
        var current = Summon(kind);
        state.AddRecall(old);
        state.AddRecall(current);

        state.RemoveRecall(old);

        Assert.Same(current, state.FindRecall(kind, 42));
        Assert.Same(current, Assert.Single(state.RecallsInView(witness)));
        Assert.False(old.InMap);
        Assert.True(current.InMap);
    }

    [Fact]
    public void LateMonsterMoveCannotReinsertTheOldOccupantOrDisplaceTheRespawn()
    {
        var state = new MapState();
        var near = Enter(state, 1);
        var far = Enter(state, 2, 224);
        var old = Mob();
        var current = Mob();
        state.AddMonster(old);
        state.RemoveMonster(old);
        state.AddMonster(current);

        var result = state.MoveMonster(old, 224, 32);

        Assert.Same(CellDiff.None, result);
        Assert.Equal(32f, old.PosX);
        Assert.Same(current, Assert.Single(state.MonstersInView(near)));
        Assert.Empty(state.MonstersInView(far));
    }

    [Fact]
    public void LateSummonMoveCannotReinsertTheOldOccupantOrDisplaceTheRespawn()
    {
        var state = new MapState();
        var near = Enter(state, 1);
        var far = Enter(state, 2, 224);
        var old = Summon();
        var current = Summon();
        state.AddRecall(old);
        state.RemoveRecall(old);
        state.AddRecall(current);

        var result = state.MoveRecall(old, 224, 32);

        Assert.Same(CellDiff.None, result);
        Assert.Equal(32f, old.PosX);
        Assert.Same(current, Assert.Single(state.RecallsInView(near)));
        Assert.Empty(state.RecallsInView(far));
    }

    [Fact]
    public void ReplacingObjectsInDifferentCellsLeavesNoGhostInTheOriginalView()
    {
        var state = new MapState();
        var near = Enter(state, 1);
        var far = Enter(state, 2, 224);
        state.AddMonster(Mob());
        state.AddRecall(Summon());
        var monster = Mob(224);
        var recall = Summon(x: 224);

        state.AddMonster(monster);
        state.AddRecall(recall);

        Assert.Empty(state.MonstersInView(near));
        Assert.Empty(state.RecallsInView(near));
        Assert.Same(monster, Assert.Single(state.MonstersInView(far)));
        Assert.Same(recall, Assert.Single(state.RecallsInView(far)));
    }

    private static EntityHandle Active(MapState state, EntityLifetime life)
    {
        var handle = Assert.IsType<EntityHandle>(life.Current);
        Assert.Same(state.Owner, life.Owner);
        Assert.True(state.IsCurrent(handle));
        return handle;
    }

    [Fact]
    public void AnotherMapStateCannotAcquireOrRemoveAnActiveMonster()
    {
        var first = new MapState();
        var second = new MapState();
        var witness = Enter(first, 1);
        var otherWitness = Enter(second, 1);
        var original = Mob();
        var other = Mob();
        first.AddMonster(original);
        second.AddMonster(other);
        var a = Active(first, original.Entity);
        var b = Active(second, other.Entity);
        Assert.Equal(a.Key, b.Key);

        Assert.Throws<InvalidOperationException>(() => second.AddMonster(original));
        Assert.Same(CellDiff.None, second.MoveMonster(original, 224, 32));
        second.RemoveMonster(original);

        Assert.Equal(a, Active(first, original.Entity));
        Assert.Equal(b, Active(second, other.Entity));
        Assert.False(first.IsCurrent(b));
        Assert.False(second.IsCurrent(a));
        Assert.Same(original, Assert.Single(first.MonstersInView(witness)));
        Assert.Same(other, Assert.Single(second.MonstersInView(otherWitness)));
    }

    [Fact]
    public void DelayedAiRejectsAReusedMonsterObjectWithTheSameHostKey()
    {
        var h = new MapTestHarness();
        var monster = Mob();
        var script = new AiScript(1);
        // As in AiEngineTests, an unhandled kind uses the row delay and ChgMode makes completion visible.
        script.Bind((byte)AiTrigger.Defend, 0, new AiBinding(new AiCommandTemplate(100, (AiCommandKind)200), 500, false));
        script.Bind((byte)AiTrigger.AiComplete, 100, new AiBinding(new AiCommandTemplate(101, AiCommandKind.ChgMode), 0, false));
        monster.Ai = script;
        monster.HostId = 7;
        h.State.AddMonster(monster);
        var old = Active(h.State, monster.Entity);
        var hostKey = monster.HostKey;
        h.Service.OnAiEvent(monster, AiTrigger.Defend, 0, 7);
        Assert.Equal(1, h.Service.PendingAiCount);

        h.State.RemoveMonster(monster);
        h.State.AddMonster(monster);
        Assert.Equal(hostKey, monster.HostKey);
        Assert.False(h.State.IsCurrent(old));
        Assert.NotEqual(old.Id, Active(h.State, monster.Entity).Id);
        h.Service.RunScheduledAi(500);

        Assert.Equal(0, h.Service.PendingAiCount);
        Assert.Equal(0, monster.Mode);
        h.Service.OnAiEvent(monster, AiTrigger.Defend, 0, 7);
        h.Service.RunScheduledAi(1000);
        Assert.Equal(1, monster.Mode);
    }

    [Fact]
    public void AllKindsCanUseTheSameWireNumberAndStillResolveIndependently()
    {
        var state = new MapState(groupId: 7);
        var owner = Enter(state, 1);
        var player = Enter(state, 42);
        var monster = Mob();
        var summon = Summon();
        var companion = Summon(RecallMon.OtCompanion);
        var placed = Summon(RecallMon.OtSelf);
        var npc = new Npc { Id = 42 };
        var gate = new MapGate { GateId = 42, Channel = 1 };
        var lever = new MapSwitch { SwitchId = 42, Channel = 1 };
        owner.Char!.Recalls.Add(42, summon);
        owner.Char.CompanionObjs.Add(42, companion);
        owner.Char.SelfObjs.Add(42, placed);
        state.AddMonster(monster);
        state.AddRecall(summon);
        state.AddRecall(companion);
        state.AddRecall(placed);
        state.AddNpc(npc);
        state.AddGate(gate);
        state.AddSwitch(lever);

        var kinds = new (EntityLifetime Life, EntityKind Kind)[]
        {
            (player.Entity, EntityKind.Player), (monster.Entity, EntityKind.Monster),
            (summon.Entity, EntityKind.Summon), (companion.Entity, EntityKind.Companion),
            (placed.Entity, EntityKind.PlacedObject), (npc.Entity, EntityKind.Npc),
            (gate.Entity, EntityKind.Gate), (lever.Entity, EntityKind.Switch)
        };
        var ids = new HashSet<EntityId>();
        foreach (var (life, kind) in kinds)
        {
            var handle = Active(state, life);
            Assert.Equal(kind, handle.Key.Kind);
            Assert.Equal(42u, handle.Key.Number);
            Assert.Equal(7, handle.Key.Space.GroupId);
            Assert.Equal(kind == EntityKind.Npc ? 0 : 1, handle.Key.Space.Channel);
            Assert.True(ids.Add(handle.Id));
        }

        var prior = Active(state, companion.Entity);
        state.RemoveRecall(companion);
        Assert.False(state.IsCurrent(prior));
        Assert.Null(state.FindRecall(RecallMon.OtCompanion, 42));
        foreach (var (life, kind) in kinds)
            if (kind != EntityKind.Companion) Active(state, life);
    }

    [Fact]
    public async Task TeleportPreservesThePlayerAndSummonButRejectsOldPlacementCommands()
    {
        var h = new MapTestHarness();
        var (player, _) = await h.EnterAsync(1, 1, 1, x: 32, z: 32);
        var session = player.SessionId;
        var summon = Summon();
        player.Char!.Recalls.Add(summon.Id, summon);
        h.State.AddRecall(summon);
        var sourcePlayer = Active(h.State, player.Entity);
        var sourceSummon = Active(h.State, summon.Entity);
        Assert.True(h.State.CanDriveSummon(player, summon));

        var start = new PacketWriter(Msg.MW_STARTTELEPORT_REQ)
            .WriteUInt32(player.CharId).WriteUInt32(player.Key).WriteByte(player.Channel)
            .WriteUInt16(3).WriteFloat(900).WriteFloat(5).WriteFloat(700);
        await h.Service.DispatchWorldAsync(start.ToArray());

        Assert.Null(player.Entity.Current);
        Assert.Null(summon.Entity.Current);
        Assert.False(h.State.IsCurrent(sourcePlayer));
        Assert.False(h.State.IsCurrent(sourceSummon));
        Assert.False(h.State.CanDriveSummon(player, summon));
        await h.FinishTeleportAsync(player);

        var destinationPlayer = Active(h.State, player.Entity);
        var destinationSummon = Active(h.State, summon.Entity);
        Assert.Equal(session, player.SessionId);
        Assert.Equal(sourcePlayer.Id, destinationPlayer.Id);
        Assert.Equal(sourceSummon.Id, destinationSummon.Id);
        Assert.Equal(3, destinationPlayer.Key.Space.MapId);
        Assert.Equal(destinationPlayer.Key.Space, destinationSummon.Key.Space);
        Assert.False(h.State.IsCurrent(sourcePlayer));
        Assert.False(h.State.IsCurrent(sourceSummon));
        Assert.Same(summon, Assert.Single(h.State.RecallsInView(player)));
        Assert.True(h.State.CanDriveSummon(player, summon));
    }

    [Fact]
    public void ReconnectedCharacterCannotInheritControlFromAnEarlierSession()
    {
        var state = new MapState();
        var old = Enter(state, 1);
        var monster = Mob();
        monster.HostId = old.CharId;
        var summon = Summon();
        old.Char!.Recalls.Add(summon.Id, summon);
        state.AddMonster(monster);
        state.AddRecall(summon);
        Assert.True(state.CanDriveMonster(old, monster));
        Assert.True(state.CanDriveSummon(old, summon));

        old.Char.Recalls.Remove(summon.Id);
        Assert.False(state.CanDriveSummon(old, summon));
        old.Char.Recalls.Add(summon.Id, summon);

        var original = Active(state, old.Entity);
        state.Remove(old);
        var current = Enter(state, old.CharId);
        // Even a stale reference in the new character's summon list cannot transfer ownership.
        current.Char!.Recalls.Add(summon.Id, summon);
        Assert.NotEqual(old.SessionId, current.SessionId);
        Assert.NotEqual(original.Id, Active(state, current.Entity).Id);
        Assert.False(state.IsCurrent(original));
        Assert.False(state.CanDriveMonster(old, monster));
        Assert.False(state.CanDriveSummon(old, summon));
        Assert.False(state.CanDriveMonster(current, monster));
        Assert.False(state.CanDriveSummon(current, summon));
    }
}
