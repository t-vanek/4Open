using TMap.Data;
using TMap.Protocol;
using TMap.Server.Map;
using Xunit;

namespace TMap.Server.Tests;

public class SpawnOccurrenceTests
{
    // One deterministic slot. The chart and timings are test inputs, not production balance data.
    private static async Task<(MapTestHarness h, FakeClientChannel client, Monster monster)>
        SpawnAsync(uint leaveDelay, bool regen, AiCondition? guard = null, bool loop = false,
            byte spawnProbability = 100, uint spawnDelay = 2000, bool timed = false)
    {
        var t = new TemplateStore();
        t.MonsterTemplates[500] = new MonsterTemplate(500, 5, 900);
        t.MonAttrs[TemplateStore.MonAttrKey(900, 5)] = new MonAttrRow(900, 5, 5, 50, 100);
        t.MonsterSpawns.Add(new MonsterSpawnDef(
            new MonSpawnRow(Id: 7, MapId: 0, PosX: 100, PosY: 0, PosZ: 100, Dir: 0, Country: 0,
                Count: 1, Range: 0, Prob: spawnProbability, Region: 7, Delay: spawnDelay, Event: timed ? (byte)2 : (byte)0),
            new List<MapMonRow> { new(7, 500, 0, 0, 100) }));
        var h = new MapTestHarness(t);
        h.Service.CombatRng = new Random(1);
        h.Service.SpawnRng = new FixedRandom(0);
        h.Service.InitMonsterSpawns();
        var (player, client) = await h.EnterAsync(1, 1, 1, x: 100, z: 100);
        await h.Service.OnTimerAsync();
        await h.Service.OnTimerAsync();
        if (timed) Assert.True(h.Service.AddTimelimitedMon(7, 1, 0, nowMs: 2000));
        var m = Assert.Single(h.State.AllMonsters());
        m.Ai = new AiScript(1);
        m.Ai.Bind((byte)AiTrigger.Dead, 0, new AiBinding(new AiCommandTemplate(1, AiCommandKind.Leave), leaveDelay, true));
        if (regen)
        {
            var command = new AiCommandTemplate(2, AiCommandKind.Regen);
            if (guard is { } condition) command.Conditions.Add(condition);
            m.Ai.Bind((byte)AiTrigger.Delete, 0, new AiBinding(command, 0, loop));
        }
        client.Clear();
        await h.CastAndHitAsync(player, MapTestHarness.DefendReq(1, m.Id));
        Assert.True(client.Has(Msg.CS_DIE_ACK));
        Assert.True(m.Dead);
        Assert.False(m.HasLoot);
        return (h, client, m);
    }

    [Theory]
    [InlineData(1000u, 1)]    // The script removes the corpse.
    [InlineData(45000u, 30)]  // The expiry sweep wins. The old Leave is still due at t+45s.
    public async Task ScriptedDeathReturnsOneFreshMonsterAfterOneSpawnDelay(uint leaveDelay, int removalSecond)
    {
        var (h, client, original) = await SpawnAsync(leaveDelay, regen: true);
        var old = Assert.IsType<FourOpen.Game.EntityHandle>(original.Entity.Current);
        for (int second = 1; second < removalSecond; second++)
        {
            await h.Service.OnTimerAsync();
            Assert.Same(original, h.State.FindMonster(original.Id));
        }
        await h.Service.OnTimerAsync();
        Assert.Null(h.State.FindMonster(original.Id));
        Assert.Single(client.WithId(Msg.CS_DELMON_ACK));
        await h.Service.OnTimerAsync();
        Assert.Null(h.State.FindMonster(original.Id));
        await h.Service.OnTimerAsync();
        var fresh = Assert.Single(h.State.AllMonsters());
        Assert.Equal(original.Id, fresh.Id);
        Assert.NotSame(original, fresh);
        Assert.False(h.State.IsCurrent(old));
        Assert.Null(original.Entity.Id);
        Assert.NotEqual(old.Id, fresh.Entity.Id);
        Assert.False(fresh.Dead);
        Assert.Equal(fresh.MaxHp, fresh.Hp);
        for (int second = removalSecond + 3; second <= 46; second++) await h.Service.OnTimerAsync();
        Assert.Same(fresh, h.State.FindMonster(original.Id));
        Assert.Single(client.WithId(Msg.CS_DELMON_ACK));
        Assert.Single(client.WithId(Msg.CS_ADDMON_ACK));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(AiConditionKind.Prob)]
    [InlineData(AiConditionKind.Mode)]
    public async Task EarlyLeaveRequiresAnEligibleRegenCommand(AiConditionKind? gate)
    {
        AiCondition? guard = gate is { } kind ? new AiCondition(kind, kind == AiConditionKind.Prob ? 0u : 255u) : null;
        var (h, client, _) = await SpawnAsync(1000, regen: guard.HasValue, guard);
        for (int i = 0; i < 35; i++) await h.Service.OnTimerAsync();
        Assert.Empty(h.State.AllMonsters());
        Assert.Single(client.WithId(Msg.CS_DELMON_ACK));
        Assert.False(client.Has(Msg.CS_ADDMON_ACK));
    }

    [Theory]
    [InlineData(0u, false)]
    [InlineData(2000u, true)]
    public async Task TimeoutWithoutRemoveReleasesSlotForExplicitSpawnOnly(uint delay, bool remove)
    {
        var (h, client, original) = await SpawnAsync(1000, regen: true, spawnDelay: delay, timed: true);
        var old = Assert.IsType<FourOpen.Game.EntityHandle>(original.Entity.Current);
        original.Remove = remove;
        await h.Service.OnTimerAsync();
        Assert.False(h.State.IsCurrent(old));
        Assert.Single(client.WithId(Msg.CS_DELMON_ACK));

        h.Service.RunMonsterRegen(60_000);
        Assert.Empty(h.State.AllMonsters());
        Assert.True(h.Service.AddTimelimitedMon(7, 1, 0, nowMs: 60_000));
        var fresh = Assert.Single(h.State.AllMonsters());
        Assert.Equal(original.Id, fresh.Id);
        Assert.NotEqual(old.Id, fresh.Entity.Id);
        Assert.Single(client.WithId(Msg.CS_ADDMON_ACK));
    }

    [Fact]
    public async Task TimeoutPreservesTheRegenScheduledBySynchronousRemove()
    {
        var (h, client, original) = await SpawnAsync(1000, regen: false, spawnDelay: 0, timed: true);
        original.Ai!.Bind((byte)AiTrigger.Timeout, 0, new AiBinding(new AiCommandTemplate(3, AiCommandKind.Remove), 0, false));
        await h.Service.OnTimerAsync();
        Assert.Empty(h.State.AllMonsters());
        await h.Service.OnTimerAsync();
        Assert.NotSame(original, Assert.Single(h.State.AllMonsters()));
        Assert.Single(client.WithId(Msg.CS_DELMON_ACK));
        Assert.Single(client.WithId(Msg.CS_ADDMON_ACK));
    }

    [Theory]
    [InlineData(false, 0, false)] // A failed one-shot has no second attempt.
    [InlineData(true, 0, true)]   // The next attempt passes both checks.
    [InlineData(true, 99, false)] // Failing the command guard stops the loop.
    public async Task FailedRollRetriesOnlyAnEligibleLoopingRegen(bool loop, int retryRoll, bool returns)
    {
        var (h, _, _) = await SpawnAsync(1000, regen: true, new AiCondition(AiConditionKind.Prob, 50),
            loop: loop, spawnProbability: 25);
        await h.Service.OnTimerAsync(); // Leave at 3 s, first regen due at 5 s.
        h.Service.SpawnRng = new FixedRandom(40); // Passes the command guard but loses the spawn roll.
        h.Service.RunMonsterRegen(5000);
        Assert.Empty(h.State.AllMonsters());

        h.Service.SpawnRng = new FixedRandom(retryRoll);
        h.Service.RunMonsterRegen(6999);
        Assert.Empty(h.State.AllMonsters());
        h.Service.RunMonsterRegen(7000);
        Assert.Equal(returns, h.State.AllMonsters().Any());
        h.Service.SpawnRng = new FixedRandom(0);
        h.Service.RunMonsterRegen(9000);
        Assert.Equal(returns, h.State.AllMonsters().Any());
    }
}
