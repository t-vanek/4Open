using System.Runtime.CompilerServices;
using FourOpen.Game;
using FourOpen.Game.Runtime;
using TMap.Data;
using TMap.Protocol;
using TMap.Server.Map;
using Xunit;

namespace TMap.Server.Tests;

/// <summary>S2 compares the same MapService inputs on two independent in-memory maps.
/// The reference executes the serial dispatcher directly. The second runs on RegionRuntime.</summary>
public class MapRegionTimingTests
{
    private const int Seed = 12;
    private const uint PlayerId = 9, ScriptedId = 0x60001, SweptId = 0x60002;
    private const ushort Stop = 900, Cast = 901;
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_tickSeconds")]
    private static extern ref uint TickSeconds(MapService service);

    private sealed record Step(string Input, uint Now, float Position, uint LastMove, uint Hp, uint Mp,
        int Buffs, bool QuestExpired, uint QuestRemaining, uint Cooldown, int PendingAi, long RoamNext,
        int PlayerPackets, int ObserverPackets);

    private sealed class Scene(MapTestHarness h, ClientSession owner, FakeClientChannel client,
        FakeClientChannel observer, Skill skill, Monster swept)
    {
        public readonly List<Step> Steps = [];
        public FakeClientChannel Client => client;
        public FakeClientChannel Observer => observer;

        private void Capture(string input)
        {
            var ch = owner.Char!;
            var quest = ch.Quests[100];
            uint now = h.Service.NowMs;
            Steps.Add(new(input, now, ch.PosX, ch.LastMoveMs, ch.Hp, ch.Mp, ch.MaintainSkills.Count,
                quest.TimerExpired, quest.RemainingTimer(now), skill.GetReuseRemainTick(now),
                h.Service.PendingAiCount, swept.RoamNextMs, client.Sent.Count, observer.Sent.Count));
        }

        public async ValueTask Tick()
        {
            await h.Service.OnTimerAsync();
            Capture("tick");
        }

        public async ValueTask Packet(byte[] packet)
        {
            await h.Service.DispatchClientAsync(owner, packet);
            Capture(PacketHeader.ReadId(packet) == Msg.CS_MOVE_REQ ? "move" : "cast");
        }
    }

    [Theory]
    [InlineData(1, false, false)]
    [InlineData(1, true, false)]
    [InlineData(1, false, true)]
    [InlineData(1, true, true)]
    [InlineData(4, false, false)]
    [InlineData(4, true, false)]
    [InlineData(4, false, true)]
    [InlineData(4, true, true)]
    public async Task MovementThenSimultaneousCastAndTickMatchTheSerialMap(int workers, bool packetFirst, bool wrap)
    {
        var move = MapTestHarness.MoveReq(0, 101, 0, 100, 90, 2, action: 3);
        var cast = MapTestHarness.SkillUseReq(PlayerId, Cast);
        var reference = await CreateScene(wrap);
        await reference.Tick();
        await reference.Tick();
        await reference.Packet(move);
        if (packetFirst) await reference.Packet(cast);
        await reference.Tick();
        if (!packetFirst) await reference.Packet(cast);
        AssertReference(reference, packetFirst, wrap);

        var scheduled = await CreateScene(wrap);
        var clock = new ManualRegionTime();
        await using var runtime = new RegionRuntime(new RegionLimits { Workers = workers }, clock, automaticTimers: false);
        var region = runtime.AddRegion(new RegionKey(new EntitySpace(1, 0), "map"));
        using var timer = region.Schedule(Second, _ => scheduled.Tick(), Second);
        async Task Drain()
        {
            // A marker after the timer also waits for rearming before the next manual advance.
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.Equal(Admission.Accepted, await region.PostAsync(_ =>
            {
                done.SetResult();
                return ValueTask.CompletedTask;
            }));
            await done.Task.WaitAsync(Watchdog);
        }
        async Task Post(byte[] packet) =>
            Assert.Equal(Admission.Accepted, await region.PostAsync(_ => scheduled.Packet(packet), bytes: packet.Length));

        for (int i = 0; i < 2; i++)
        {
            clock.Advance(Second);
            runtime.Pulse();
            await Drain();
        }
        clock.Advance(TimeSpan.FromMilliseconds(999));
        runtime.Pulse();
        await Post(move);
        await Drain();
        clock.Advance(TimeSpan.FromMilliseconds(1));
        if (packetFirst) await Post(cast);
        runtime.Pulse();
        if (!packetFirst) await Post(cast);
        await runtime.StopAsync().WaitAsync(Watchdog);

        Assert.Equal(reference.Steps, scheduled.Steps);
        AssertPackets(reference.Client, scheduled.Client);
        AssertPackets(reference.Observer, scheduled.Observer);
        Assert.Equal(1, region.Stats.PeakConcurrency);
    }

    private static void AssertPackets(FakeClientChannel reference, FakeClientChannel actual)
    {
        Assert.False(reference.Closed);
        Assert.False(actual.Closed);
        Assert.Equal(reference.Sent.Count, actual.Sent.Count);
        for (int i = 0; i < reference.Sent.Count; i++)
            Assert.Equal(reference.Sent[i], actual.Sent[i]);
    }

    private static void AssertReference(Scene scene, bool packetFirst, bool wrap)
    {
        var move = scene.Steps[2];
        var tick = scene.Steps[packetFirst ? 4 : 3];
        Assert.Equal((1000u, 2000u), (scene.Steps[0].QuestRemaining, scene.Steps[0].Cooldown));
        Assert.Equal(("move", 101f, wrap ? 4_294_967_000u : 3000u), (move.Input, move.Position, move.LastMove));
        Assert.Equal((0, 1), (move.PlayerPackets, move.ObserverPackets));
        Assert.Equal((50u, 50u, 1, 1000u), (move.Hp, move.Mp, move.Buffs, move.Cooldown));
        // Quest timeouts use strict '>'. A remaining time of zero at the exact deadline is still live.
        Assert.Equal((false, 0u, 1), (move.QuestExpired, move.QuestRemaining, move.PendingAi));
        Assert.Equal(("tick", wrap ? 704u : 4000u), (tick.Input, tick.Now));
        Assert.Equal((60u, 55u, 0, true, 0), (tick.Hp, tick.Mp, tick.Buffs, tick.QuestExpired, tick.PendingAi));
        Assert.Equal(0u, tick.Cooldown);
        Assert.Equal(packetFirst ? 0u : 3000u, scene.Steps[^1].Cooldown);
        Assert.True(tick.RoamNext > move.RoamNext);
        Assert.Single(scene.Observer.WithId(Msg.CS_MOVE_ACK));
        var client = scene.Client;
        var result = new PacketReader(Assert.Single(client.WithId(Msg.CS_SKILLUSE_ACK)));
        Assert.Equal((byte)(packetFirst ? SkillUseResult.SpeedyUse : SkillUseResult.Success), result.ReadByte());
        var timerPackets = client.Sent.Select(p => PacketHeader.ReadId(p))
            .Where(id => id is Msg.CS_SKILLEND_ACK or Msg.CS_QUESTUPDATE_ACK or Msg.CS_HPMP_ACK or Msg.CS_MONACTION_ACK);
        Assert.Equal(new[]
        {
            Msg.CS_SKILLEND_ACK, Msg.CS_QUESTUPDATE_ACK, Msg.CS_HPMP_ACK,
            Msg.CS_MONACTION_ACK, Msg.CS_MONACTION_ACK
        }, timerPackets);
        var end = new PacketReader(Assert.Single(client.WithId(Msg.CS_SKILLEND_ACK)));
        Assert.Equal((PlayerId, (byte)1, Stop, 0), (end.ReadUInt32(), end.ReadByte(), end.ReadUInt16(), end.Remaining));
        var bars = new PacketReader(Assert.Single(client.WithId(Msg.CS_HPMP_ACK)));
        Assert.Equal((PlayerId, (byte)1, 200u, 60u, 100u, 55u, 0),
            (bars.ReadUInt32(), bars.ReadByte(), bars.ReadUInt32(), bars.ReadUInt32(), bars.ReadUInt32(), bars.ReadUInt32(), bars.Remaining));
        var quest = new PacketReader(Assert.Single(client.WithId(Msg.CS_QUESTUPDATE_ACK)));
        Assert.Equal((100u, 2000u, (byte)6, (byte)0, (byte)QuestTermStatus.Failed),
            (quest.ReadUInt32(), quest.ReadUInt32(), quest.ReadByte(), quest.ReadByte(), quest.ReadByte()));
        Assert.Equal(new[] { ScriptedId, SweptId }, client.WithId(Msg.CS_MONACTION_ACK)
            .Select(p => new PacketReader(p).ReadUInt32()));
    }

    private static async Task<Scene> CreateScene(bool wrap)
    {
        // Same vital formulas and stop-recover effect as TimerOrderTests.
        var t = new TemplateStore { Rate1st = 1 };
        t.Formulas[8] = new FormulaRow(200, 0, 0);
        t.Formulas[9] = new FormulaRow(10, 0, 0);
        t.Formulas[19] = new FormulaRow(100, 0, 0);
        t.Formulas[20] = new FormulaRow(5, 0, 0);
        t.Classes[1] = t.Races[1] = new StatSeed(1, 1, 1, 1, 1, 1);
        var stop = new SkillTemplate(Stop, 0, 0, 0, 0, 0, 1, 1, 1, 0, 0, 0, 0, 0,
            Positive: 1, MapId: 0xFFFF, Duration: 3000);
        stop.Data.Add(new SkillDataRow(3, 6, 0, BuffLayer.StatusStopRecover, 1, 0, 0, 0));
        t.Skills[Stop] = stop;
        t.Skills[Cast] = new SkillTemplate(Cast, 0, 0, 0, 0, 0, 1, 1, 1, 3000, 0, 0, 0, 1,
            Positive: 1, MapId: 0xFFFF, Rate1stX: 1);
        var q = new QuestTemplate { QuestId = 100, Type = (byte)QuestType.Mission, TriggerType = 3, TriggerId = 500 };
        q.Terms.Add(new(2000, 6, 0));
        t.Quests[100] = q;
        var h = new MapTestHarness(t);
        var service = h.Service;
        if (wrap) TickSeconds(service) = uint.MaxValue / 1000 - 3;
        await service.OnTimerAsync();
        var ch = new Character { CharId = PlayerId, Name = "Hurt", Class = 1, Race = 1, Hp = 50, Mp = 50 };
        var skill = new Skill { SkillId = Cast, Level = 1, Template = t.Skills[Cast] };
        ch.Skills.Add(skill);
        var (owner, client) = await h.EnterAsync(PlayerId, 1, 1, ch.Name, x: 100, z: 100, preSeeded: ch);
        var viewer = new Character { CharId = 10, Name = "Viewer", Class = 1, Race = 1, Hp = 200, Mp = 100 };
        var (_, observer) = await h.EnterAsync(10, 2, 2, viewer.Name, x: 102, z: 100, preSeeded: viewer);
        service.AddNpc(new Npc { Id = 500, Type = 2, Country = 3, MapId = 0, PosX = 100, PosZ = 100 });
        service.InitQuests();
        await service.DispatchClientAsync(owner, MapTestHarness.QuestExecReq(100));
        Assert.Equal(2000u, ch.Quests[100].RemainingTimer(service.NowMs));
        await service.DispatchClientAsync(owner, MapTestHarness.SkillUseReq(PlayerId, Cast));
        Assert.Equal(3000u, skill.GetReuseRemainTick(service.NowMs));
        // The last recovery and the effect start share an anchor on both sides of uint wrap.
        ch.RecoverHpTick = ch.RecoverMpTick = service.NowMs;
        Assert.True(service.ForceMaintain(owner, ch, Stop, PlayerId, 1, PlayerId, 1, 0));

        var script = new AiScript(1);
        script.Bind((byte)AiTrigger.EnterLb, 0, new AiBinding(new AiCommandTemplate(14, AiCommandKind.Roam), 600, false));
        var scripted = Mob(ScriptedId);
        scripted.Ai = script;
        var swept = Mob(SweptId);
        swept.RoamNextMs = TickSeconds(service) * 1000L + 3000;
        service.SpawnMonster(scripted);
        service.SpawnMonster(swept);
        // Seed 12 makes the first TAICHART roam due in 2,988 ms. Both AI paths then draw their
        // destinations from this same stream. The scheduler must preserve their order and payloads.
        service.SpawnRng = new Random(Seed);
        await service.DispatchClientAsync(owner, MapTestHarness.EnterLbReq(PlayerId, PlayerId, 1, scripted.Id));
        Assert.Equal(1, service.PendingAiCount);
        client.Clear();
        observer.Clear();
        return new Scene(h, owner, client, observer, skill, swept);
    }

    private static Monster Mob(uint id) => new()
    {
        Id = id, ChartId = 500, Level = 5, Hp = 100, MaxHp = 100, Mp = 50, MaxMp = 50,
        PosX = 100, StartX = 100, PosZ = 100, StartZ = 100, Area = 10, Status = 1, Channel = 1
    };
}
