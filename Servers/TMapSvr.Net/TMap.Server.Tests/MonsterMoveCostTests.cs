using System.Diagnostics;
using TMap.Protocol;
using TMap.Server.Map;
using Xunit;
using Xunit.Abstractions;

namespace TMap.Server.Tests;

// Report costs separately from correctness. Wall time varies with the test runner and hardware.
public class MonsterMoveCostTests(ITestOutputHelper output)
{
    private static byte[] Request(Monster[] monsters, float x)
    {
        var w = new PacketWriter(Msg.CS_MONMOVE_REQ);
        w.WriteUInt16((ushort)monsters.Length);
        foreach (var m in monsters)
        {
            w.WriteUInt32(m.Id);
            w.WriteByte(Monster.OtMon);
            w.WriteByte(1);
            w.WriteUInt16(0);
            w.WriteFloat(x);
            w.WriteFloat(12);
            w.WriteFloat(32);
            w.WriteUInt16(0);
            w.WriteUInt16(100);
            w.WriteByte(1);
            w.WriteByte(1);
            w.WriteByte(3);
        }
        return w.ToArray();
    }

    [Theory]
    [InlineData(1, 20000)]
    [InlineData(16, 3000)]
    public async Task WarmAcceptedRequests(int count, int iterations)
    {
        var h = new MapTestHarness();
        var (driver, hostChannel) = await h.EnterAsync(1, 1, 1, "Alice", x: 32, z: 32);
        var (_, observer) = await h.EnterAsync(2, 2, 2, "Bob", x: 38, z: 32);
        var monsters = new Monster[count];
        for (int i = 0; i < count; i++)
        {
            var m = new Monster { Id = (uint)(50 + i), ChartId = 1, Level = 1, Hp = 100, MaxHp = 100,
                PosX = 32, PosZ = 32, StartX = 32, StartZ = 32, Channel = 1, MapId = 0,
                HostId = driver.CharId, Status = 1 };
            h.State.AddMonster(m);
            monsters[i] = m;
        }
        hostChannel.Clear();
        observer.Clear();
        var a = Request(monsters, 33);
        var b = Request(monsters, 34);

        void Send(int index)
        {
            var task = h.Service.DispatchClientAsync(driver, (index & 1) == 0 ? a : b);
            if (!task.IsCompletedSuccessfully) throw new InvalidOperationException("Dispatch must be synchronous.");
            if (observer.Sent.Count != 1 || hostChannel.Sent.Count != 0 ||
                monsters[0].PosX != 33 + (index & 1) || monsters[^1].PosX != 33 + (index & 1))
                throw new InvalidOperationException("Rejected request, unexpected fanout, or position mismatch.");
        }

        for (int i = 0; i < 4096; i++)
        {
            Send(i);
            observer.Clear();
        }

        for (int sample = 0; sample < 7; sample++)
        {
            var thread = Environment.CurrentManagedThreadId;
            var bytes = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            for (int i = 0; i < iterations; i++)
            {
                Send(i);
                if (i + 1 != iterations) observer.Clear();
            }
            var elapsed = Stopwatch.GetElapsedTime(start);
            bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
            Assert.Equal(thread, Environment.CurrentManagedThreadId);
            byte[] packet = Assert.Single(observer.Sent);
            Assert.Equal(Msg.CS_MONMOVE_ACK, PacketHeader.ReadId(packet));
            var reader = new PacketReader(packet);
            Assert.Equal(count, reader.ReadUInt16());
            foreach (var m in monsters)
            {
                Assert.Equal((34f, 12f, 32f), (m.PosX, m.PosY, m.PosZ));
                Assert.Equal(0u, m.CellKey);
                Assert.Equal(m.Id, reader.ReadUInt32());
                Assert.Equal(Monster.OtMon, reader.ReadByte());
                Assert.Equal((34f, 12f, 32f), (reader.ReadFloat(), reader.ReadFloat(), reader.ReadFloat()));
                reader.ReadUInt16(); reader.ReadUInt16(); reader.ReadByte(); reader.ReadByte();
                Assert.Equal(3, reader.ReadByte());
            }
            Assert.Equal(0, reader.Remaining);
            observer.Clear();
            output.WriteLine($"{count} monsters, {iterations} packets, sample {sample + 1}: " +
                $"{bytes / iterations} B/packet, {elapsed.TotalNanoseconds / iterations:F1} ns/packet");
        }
    }
}
