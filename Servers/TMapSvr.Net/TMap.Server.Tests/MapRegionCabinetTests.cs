using FourOpen.Game;
using FourOpen.Game.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using TMap.Data;
using TMap.Protocol;
using TMap.Server.Map;
using Xunit;

namespace TMap.Server.Tests;

public class MapRegionCabinetTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    public enum Operation { PutIn, TakeOut, Rollback }

    // Keep the real ordered DB lane, journal drain, packet dispatch and region. Only the
    // three stored procedures and the underlying journal storage are replaced.
    private sealed class Cabinet : IDisposable
    {
        private readonly IDisposable _lease;
        public readonly MemorySaveQueueStore Journal = new();
        public readonly FakeClientChannel Client = new();
        public readonly FakeWorldSink World = new();
        public readonly Inven Bag = new() { InvenId = 0, SlotCount = 1 };
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<Operation> Attempts = [];
        public readonly MapService Service;
        public readonly ClientSession Actor;
        public readonly byte[] Request;
        public readonly ushort Reply;
        public ItemSaveData? Returned;

        public Cabinet(Operation operation, bool skipRollback = false)
        {
            var templates = new TemplateStore();
            templates.Items[600] = new ItemTemplate(600, 0, new float[4], Stack: 50, IsSell: 5);
            var ch = new Character { CharId = 1, GuildId = 77, GuildDuty = 2, Level = 30 };
            Actor = new ClientSession(Client) { CharId = 1, Key = 2, IsMain = true, State = EnterState.InGame, Char = ch };
            ch.Invens.Add(Bag);
            if (operation != Operation.TakeOut)
                Bag.Items.Add(new Item { ItemSlot = 0, TemplateId = 600, Count = 50, DlId = 900, Template = templates.Item(600) });
            bool put = operation == Operation.PutIn;
            Request = put
                ? new PacketWriter(Msg.CS_GUILDCABINETPUTIN_REQ).WriteByte(0).WriteByte(0).WriteByte(4).ToArray()
                : new PacketWriter(Msg.CS_GUILDCABINETTAKEOUT_REQ).WriteUInt32(11).WriteByte(4).WriteByte(0).WriteByte(0).ToArray();
            Reply = put ? Msg.CS_GUILDCABINETPUTIN_ACK : Msg.CS_GUILDCABINETTAKEOUT_ACK;

            async Task Execute(Operation action)
            {
                Attempts.Add(action);
                if (action != operation) return;
                Started.TrySetResult();
                await Release.Task.WaitAsync(Timeout);
            }

            Service = new MapService(new MapServerOptions(), new MapState(), World,
                new GameDatabase(""), templates, NullLogger<MapService>.Instance)
            {
                SaveQueueStore = Journal,
                GuildCabinetStore = new(
                    async (guild, item) =>
                    {
                        await Execute(Operation.PutIn);
                        return (0, 11u);
                    },
                    async (guild, slot, count) =>
                    {
                        await Execute(Operation.TakeOut);
                        if (skipRollback) Journal.LoseLease = true;
                        return (0, new ItemSaveData(901, 0, 0, 0, 600, 0, count, 0, 0, 0, 0, 0, 0,
                            new byte[6], new ushort[6], new uint[6], 0, 0));
                    },
                    async (guild, slot, item) =>
                    {
                        await Execute(Operation.Rollback);
                        Returned = item;
                    })
            };
            Service.State.Register(Actor);
            Service.ApplyItemIdSeed(1000);
            _lease = Service.OpenSaveQueue()!;
        }

        public MapRegion Attach(RegionRuntime host) =>
            new(host, new RegionKey(new EntitySpace(1, 0), "map"), Service, default, []);

        public async Task Submit(MapRegion map) =>
            Assert.Equal(Admission.Accepted, await map.SubmitAsync(BatchItem.ClientPacket(Actor, Request)));

        public byte Result() => new PacketReader(Assert.Single(Client.WithId(Reply))).ReadByte();
        public void Dispose() => _lease.Dispose();
    }

    [Theory]
    [InlineData(Operation.PutIn, Msg.CS_UPDATEITEM_ACK, Msg.MW_GUILDCABINETPUTIN_ACK)]
    [InlineData(Operation.PutIn, Msg.CS_DELITEM_ACK, Msg.MW_GUILDCABINETPUTIN_ACK)]
    [InlineData(Operation.TakeOut, Msg.CS_ADDITEM_ACK, Msg.MW_GUILDCABINETTAKEOUT_ACK)]
    [InlineData(Operation.Rollback, 0, Msg.MW_GUILDCABINETLIST_ACK)]
    public async Task StopWaitsForFinalWriteAndAppliesOnceWithoutAnotherTick(Operation operation, ushort update, ushort world)
    {
        using var c = new Cabinet(operation);
        if (update == Msg.CS_DELITEM_ACK) Assert.Single(c.Bag.Items).Count = 4;
        await using var host = new RegionRuntime(timeProvider: new ManualRegionTime(), automaticTimers: false);
        using var map = c.Attach(host);
        await c.Submit(map);
        try
        {
            await c.Started.Task.WaitAsync(Timeout);
            Assert.Equal(Admission.Accepted, await map.SubmitAsync(BatchItem.ClientDisconnected(c.Actor)));
            Assert.False(host.StopAsync().IsCompleted);
            Assert.Equal(EnterState.InGame, c.Actor.State);
            Assert.Empty(c.Client.Sent);
            Assert.Empty(c.World.Sent);
        }
        finally { c.Release.TrySetResult(); }
        await host.StopAsync().WaitAsync(Timeout);
        Assert.Equal(0u, c.Service.NowMs);
        Assert.Equal(EnterState.Disconnected, c.Actor.State);
        Assert.Null(c.Actor.Char!.GuildItem);
        Assert.Equal(operation == Operation.Rollback ? 4 : 0, c.Result());
        Assert.Equal(update == 0 ? new[] { c.Reply } : new[] { update, c.Reply },
            c.Client.Sent.Select(p => PacketHeader.ReadId(p)));
        Assert.Equal(world, PacketHeader.ReadId(Assert.Single(c.World.Sent)));
        if (update == Msg.CS_DELITEM_ACK) Assert.Empty(c.Bag.Items);
        else
        {
            var item = Assert.Single(c.Bag.Items);
            Assert.Equal(operation switch { Operation.PutIn => 46, Operation.TakeOut => 4, _ => 50 }, item.Count);
            if (operation == Operation.TakeOut) Assert.NotEqual(901, item.DlId);
        }
        if (operation == Operation.Rollback) Assert.Equal(4, c.Returned!.Value.Count);
        Assert.Equal(operation == Operation.Rollback ? new[] { Operation.TakeOut, Operation.Rollback } : [operation], c.Attempts);
        await c.Service.OnTimerAsync();
        Assert.Single(c.Client.WithId(c.Reply));
        Assert.Single(c.World.WithId(world));
    }

    [Theory]
    [InlineData(Operation.PutIn)]
    [InlineData(Operation.TakeOut)]
    public async Task JournalDrainFailureRefusesWithoutStartingWrite(Operation operation)
    {
        using var c = new Cabinet(operation);
        c.Journal.LoseLease = true;
        await using var host = new RegionRuntime(automaticTimers: false);
        using var map = c.Attach(host);
        await c.Submit(map);
        await host.StopAsync().WaitAsync(Timeout);
        Assert.Empty(c.Attempts);
        Assert.Equal(9, c.Result());
        Assert.Null(c.Actor.Char!.GuildItem);
        Assert.Equal(operation == Operation.PutIn ? 50 : 0, c.Bag.Items.Sum(i => i.Count));
        Assert.Equal(Msg.MW_GUILDCABINETLIST_ACK, PacketHeader.ReadId(Assert.Single(c.World.Sent)));
    }

    [Theory]
    [InlineData((byte)1)]
    [InlineData((byte)5)]
    public async Task SkippedDepositCannotLoseAnItemWhenOnlyTheSourceSlotHasRoom(byte initialCount)
    {
        using var c = new Cabinet(Operation.PutIn);
        var equip = new Inven { InvenId = Proto.InvenEquip, SlotCount = 1 };
        var original = Assert.Single(c.Bag.Items).Clone();
        original.DlId = 902;
        original.Count = initialCount;
        equip.Items.Add(original);
        c.Actor.Char!.Invens.Add(equip);
        c.Journal.LoseLease = true;
        await using var host = new RegionRuntime(automaticTimers: false);
        using var map = c.Attach(host);
        var request = new PacketWriter(Msg.CS_GUILDCABINETPUTIN_REQ).WriteByte(Proto.InvenEquip).WriteByte(0).WriteByte(1);
        Assert.Equal(Admission.Accepted, await map.SubmitAsync(BatchItem.ClientPacket(c.Actor, request.ToArray())));
        await host.StopAsync().WaitAsync(Timeout);
        Assert.Empty(c.Attempts);
        Assert.Equal(9, c.Result());
        Assert.Equal(initialCount == 1
            ? new[] { Msg.CS_DELITEM_ACK, c.Reply, Msg.CS_ADDITEM_ACK }
            : new[] { Msg.CS_UPDATEITEM_ACK, c.Reply, Msg.CS_UPDATEITEM_ACK },
            c.Client.Sent.Select(p => PacketHeader.ReadId(p)));
        var restored = Assert.Single(equip.Items);
        Assert.Equal((902L, initialCount), (restored.DlId, restored.Count));
        Assert.Equal(50, Assert.Single(c.Bag.Items).Count);
    }

    [Theory]
    [InlineData(Operation.PutIn, false, false)]
    [InlineData(Operation.PutIn, false, true)]
    [InlineData(Operation.TakeOut, false, false)]
    [InlineData(Operation.Rollback, false, false)]
    [InlineData(Operation.Rollback, true, false)]
    public async Task UnknownWriteOrSkippedRollbackStopsRegionWithoutRetryOrConfirmation(
        Operation operation, bool skip, bool wholeStack)
    {
        using var c = new Cabinet(operation, skip);
        if (wholeStack) Assert.Single(c.Bag.Items).Count = 4;
        var host = new RegionRuntime(automaticTimers: false);
        using var map = c.Attach(host);
        if (!skip) c.Release.SetException(new IOException("Lost SQL reply"));
        await c.Submit(map);
        var failure = await Assert.ThrowsAsync<AggregateException>(() => host.StopAsync().WaitAsync(Timeout));
        Assert.Same(await map.Loop.Faulted.WaitAsync(Timeout), Assert.Single(failure.InnerExceptions).InnerException);
        Assert.Equal(skip ? 0 : 1, c.Attempts.Count(a => a == operation));
        Assert.Empty(c.Client.Sent);
        Assert.Empty(c.World.Sent);
        if (wholeStack) Assert.Empty(c.Bag.Items);
        else if (operation == Operation.PutIn) Assert.Equal(46, Assert.Single(c.Bag.Items).Count);
        if (operation == Operation.TakeOut) Assert.Empty(c.Bag.Items);
    }

    [Theory]
    [InlineData(Operation.PutIn, false)]
    [InlineData(Operation.TakeOut, false)]
    [InlineData(Operation.PutIn, true)]
    [InlineData(Operation.TakeOut, true)]
    [InlineData(Operation.Rollback, false)]
    public async Task LegacyActorStillAppliesTheReplyOnItsNextTick(Operation operation, bool lostReply)
    {
        using var c = new Cabinet(operation);
        await c.Service.DispatchClientAsync(c.Actor, c.Request).WaitAsync(Timeout);
        if (operation != Operation.Rollback) await c.Started.Task.WaitAsync(Timeout);
        if (lostReply) c.Release.SetException(new IOException("Lost SQL reply"));
        else c.Release.SetResult();
        await c.Service.RecoverPendingSavesAsync().WaitAsync(Timeout); // FIFO barrier
        Assert.False(c.Client.Has(c.Reply));
        Assert.Empty(c.World.Sent);
        await c.Service.OnTimerAsync();
        await c.Service.RecoverPendingSavesAsync().WaitAsync(Timeout);
        Assert.Equal(lostReply ? 9 : operation == Operation.Rollback ? 4 : 0, c.Result());
        if (operation == Operation.Rollback) Assert.Equal(4, c.Returned!.Value.Count);
        if (operation == Operation.PutIn && lostReply) Assert.Equal(50, Assert.Single(c.Bag.Items).Count);
        Assert.Single(c.World.Sent);
    }
}
