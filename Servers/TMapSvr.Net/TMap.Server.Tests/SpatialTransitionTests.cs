using System.Diagnostics;
using TMap.Protocol;
using TMap.Server.Map;
using Xunit;
using Xunit.Abstractions;

namespace TMap.Server.Tests;

public class SpatialTransitionTests(ITestOutputHelper output)
{
    private static ClientSession Player(uint id, float x, float z = 32) =>
        new(new FakeClientChannel())
        {
            CharId = id, Channel = 1,
            Char = new Character { CharId = id, PosX = x, PosZ = z }
        };

    // Movement writes the character first. The session still holds the previous cell key.
    private static CellDiff Move(MapGrid grid, ClientSession player, float x, float z = 32)
    {
        player.Char!.PosX = x;
        player.Char.PosZ = z;
        return grid.Relocate(player, x, z);
    }

    [Theory]
    [InlineData("player")]
    [InlineData("monster")]
    [InlineData("recall")]
    public void S1_VisibilityInBothDirections(string kind)
    {
        var grid = new MapGrid(1, 0);
        var a = Player(1, 32);
        var b = Player(2, 96);
        var c = Player(3, 160);
        grid.Add(a);
        grid.Add(b);
        grid.Add(c);

        var player = Player(4, 63);
        var monster = new Monster { Id = 4, PosX = 63, PosZ = 32 };
        var recall = new RecallMon { Id = 4, PosX = 63, PosZ = 32 };
        switch (kind)
        {
            case "player": grid.Add(player); break;
            case "monster": grid.AddMonster(monster); break;
            case "recall": grid.AddRecall(recall); break;
        }

        void Check(float x, ClientSession[] visible, ClientSession[] entered, ClientSession[] left)
        {
            var diff = kind switch
            {
                "player" => Move(grid, player, x),
                "monster" => grid.MoveMonster(monster, x, 32),
                "recall" => grid.MoveRecall(recall, x, 32),
                _ => throw new ArgumentException(kind)
            };
            var (position, key) = kind switch
            {
                "player" => (player.Char!.PosX, player.CellKey),
                "monster" => (monster.PosX, monster.CellKey),
                _ => (recall.PosX, recall.CellKey)
            };
            Assert.Equal(x, position);
            Assert.Equal((uint)x / 64, key);
            Assert.Equal(visible, grid.PlayersAround(key).Where(p => p != player));
            Assert.Equal(entered, diff.Entered);
            Assert.Equal(left, diff.Left);
            if (entered.Length + left.Length == 0) Assert.Same(CellDiff.None, diff);
            else Assert.True(diff.CellChanged);
        }

        Check(63, [a, b], [], []);
        Check(64, [a, b, c], [c], []);
        Check(95, [a, b, c], [], []);
        Check(127, [a, b, c], [], []);
        Check(128, [b, c], [], [a]);
        Check(127, [a, b, c], [a], []);
        Check(63, [a, b], [], [c]);
    }

    [Fact]
    public void CornerAndDiagonalKeepRowAndBucketOrderAcrossAllObjectKinds()
    {
        var grid = new MapGrid(1, 0);
        var mover = Player(1, 0, 0);
        grid.Add(mover);
        var last = Player(2, 128, 128);
        var first = Player(9, 128, 0);
        var second = Player(3, 128, 0);
        var middle = Player(4, 0, 128);
        foreach (var p in new[] { last, middle, first, second }) grid.Add(p);
        var monster = new Monster { Id = 1, PosX = 128 };
        var gate = new MapGate { GateId = 1, PosX = 128 };
        var sw = new MapSwitch { SwitchId = 1, PosZ = 128 };
        grid.AddMonster(monster);
        grid.AddGate(gate);
        grid.AddSwitch(sw);
        var summons = new[] { RecallMon.OtSelf, RecallMon.OtCompanion, RecallMon.OtRecall }
            .Select(type => new RecallMon { Id = 1, ObjType = type, PosZ = 128 }).ToArray();
        foreach (var summon in summons) grid.AddRecall(summon);

        float below = MathF.BitDecrement(64);
        Assert.Same(CellDiff.None, Move(grid, mover, below, below));
        Assert.Empty(grid.Neighbors(mover));
        var forward = Move(grid, mover, 64, 64);
        Assert.Equal(new[] { first, second, middle, last }, forward.Entered);
        Assert.Equal(summons, forward.EnteredRecalls);
        Assert.Same(monster, Assert.Single(forward.EnteredMonsters));
        Assert.Same(sw, Assert.Single(forward.EnteredSwitches));
        Assert.Same(gate, Assert.Single(forward.EnteredGates));
        grid.RemoveRecall(summons[1]);
        var back = Move(grid, mover, 64, below);
        Assert.Same(sw, Assert.Single(back.LeftSwitches));
        Assert.Equal(new[] { summons[0], summons[2] }, back.LeftRecalls);
        Assert.Equal(new[] { middle, last }, back.Left);
        Assert.Empty(back.LeftGates);
        var corner = Move(grid, mover, below, below);
        Assert.Same(gate, Assert.Single(corner.LeftGates));
        Assert.Same(monster, Assert.Single(corner.LeftMonsters));
        Assert.Equal(new[] { first, second }, corner.Left);
    }

    [Fact]
    public void ReentryUsesCurrentSessionAndPreservesMapChannelAndNearViewFilters()
    {
        var state = new MapState();
        var center = Player(1, 32);
        var old = Player(2, 96);
        var otherChannel = Player(3, 32);
        otherChannel.Channel = 2;
        var otherMap = Player(4, 32);
        otherMap.Char!.MapId = 1;
        var outside = Player(5, MathF.BitIncrement(96));
        foreach (var p in new[] { center, old, otherChannel, otherMap, outside }) state.EnterWorld(p);
        Assert.Equal(new[] { center, old }, state.NearView(center));
        state.Remove(old);
        Assert.Same(outside, Assert.Single(state.Neighbors(center)));
        var current = Player(2, 96);
        state.EnterWorld(current);
        Assert.Equal(new[] { center, current }, state.NearView(center));
        Assert.Contains(outside, state.InView(center));
        Assert.DoesNotContain(old, state.InView(center));
    }

    [Fact]
    public async Task CrossingSendsLeaveBeforeEnterThenMoveToCurrentObserversOnly()
    {
        var h = new MapTestHarness();
        var (mover, self) = await h.EnterAsync(1, 1, 1, "Alice", x: 96, z: 32);
        var (_, leaving) = await h.EnterAsync(2, 2, 2, "Bob", x: 32, z: 32);
        var (_, staying) = await h.EnterAsync(3, 3, 3, "Carl", x: 96, z: 32);
        var (_, joining) = await h.EnterAsync(4, 4, 4, "Dana", x: 224, z: 32);
        foreach (var channel in new[] { self, leaving, staying, joining }) channel.Clear();

        await h.Service.DispatchClientAsync(mover, MapTestHarness.MoveReq(0, 128, 0, 32, dir: 0, speed: 3));

        static void Check(byte[] packet, ushort message, uint id)
        {
            Assert.Equal(message, PacketHeader.ReadId(packet));
            Assert.Equal(id, new PacketReader(packet).ReadUInt32());
            if (message != Msg.CS_MOVE_ACK) Assert.Equal(0, packet[^1]); // exitMap / newMember
        }
        Assert.Collection(self.Sent, p => Check(p, Msg.CS_LEAVE_ACK, 2), p => Check(p, Msg.CS_ENTER_ACK, 4));
        Check(Assert.Single(leaving.Sent), Msg.CS_LEAVE_ACK, 1);
        Check(Assert.Single(staying.Sent), Msg.CS_MOVE_ACK, 1);
        Assert.Collection(joining.Sent, p => Check(p, Msg.CS_ENTER_ACK, 1), p => Check(p, Msg.CS_MOVE_ACK, 1));
    }

    [Fact]
    public void DenseGridReportsCostsForRepeatedCrossings()
    {
        var grid = new MapGrid(1, 0);
        var mover = Player(1, 127, 96);
        grid.Add(mover);
        uint id = 2;
        for (int z = 0; z < 3; z++)
            for (int x = 0; x < 4; x++)
                for (int i = 0; i < 16; i++)
                    grid.Add(Player(id++, x * 64 + i, z * 64));

        for (int i = 0; i < 64; i++) Move(grid, mover, 128 - i % 2, 96);
        const int count = 512;
        int entered = 0, left = 0;
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < count; i++)
        {
            var diff = Move(grid, mover, 128 - i % 2, 96);
            entered += diff.Entered.Count;
            left += diff.Left.Count;
        }
        var elapsed = Stopwatch.GetElapsedTime(start);
        bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
        Assert.Equal(count * 48, entered);
        Assert.Equal(count * 48, left);
        output.WriteLine($"{count} crossings: {elapsed.TotalMilliseconds:F3} ms, {bytes / count} bytes/crossing");

        Assert.Same(CellDiff.None, Move(grid, mover, 127, 96)); // Warm the shared result before measuring.
        bytes = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < count; i++) Move(grid, mover, 127 - i % 2, 96);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - bytes);
    }
}
