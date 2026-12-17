using FourOpen.Game;
using FourOpen.Game.Runtime;
using TMap.Data;
using TMap.Protocol;
using TMap.Server.Map;
using TMap.Server.Net;
using Xunit;

namespace TMap.Server.Tests;

public class MapRegionTests
{
    private static readonly RegionKey Key = new(new EntitySpace(1, 0, GroupId: 1), "map");
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class DelayedStore : IProtectedStore
    {
        public readonly TaskCompletionSource Started = Signal();
        public readonly TaskCompletionSource Commit = Signal();
        public int Attempts;
        public (uint Id, string Name, byte Option) Request;

        public async Task<(int Ret, uint ProtectedId)> ProtectedInsertAsync(uint charId, string name, byte option)
        {
            Interlocked.Increment(ref Attempts);
            Request = (charId, name, option);
            Started.TrySetResult();
            await Commit.Task.WaitAsync(Timeout);
            return (0, 2);
        }

        public Task<List<ProtectedRow>> LoadProtectedAsync(uint charId) => Task.FromResult(new List<ProtectedRow>());
        public Task ProtectedDeleteAsync(uint charId, uint protectedId) => throw new NotSupportedException();
        public Task SaveProtectedOptionAsync(uint charId, uint protectedId, byte option) => throw new NotSupportedException();
    }

    private static BatchItem Block(ClientSession actor, string name = "Bob")
    {
        var w = new PacketWriter(Msg.CS_PROTECTEDADD_REQ);
        w.WriteString(name);
        return BatchItem.ClientPacket(actor, w.ToArray());
    }

    private static BatchItem Transfer(ClientSession actor)
    {
        var w = new PacketWriter(Msg.MW_STARTTELEPORT_REQ);
        w.WriteUInt32(actor.CharId);
        w.WriteUInt32(actor.Key);
        w.WriteByte(1);
        w.WriteUInt16(7);
        w.WriteFloat(320);
        w.WriteFloat(0);
        w.WriteFloat(320);
        return BatchItem.WorldPacket(w.ToArray());
    }

    internal static async Task Marker(RegionLoop loop)
    {
        var closed = Signal();
        Assert.Equal(Admission.Accepted, await loop.PostAsync(_ =>
        {
            closed.SetResult();
            return ValueTask.CompletedTask;
        }).AsTask().WaitAsync(Timeout));
        await closed.Task.WaitAsync(Timeout);
    }

    [Fact]
    public async Task ReconnectWaitsForOldDisconnectAndWorldWaitsForItsOwnRetirement()
    {
        var h = new MapTestHarness();
        await h.Service.OnWorldConnectedAsync();
        var (ann, _) = await h.EnterAsync(1, 1, 1, "Ann");
        var store = new DelayedStore();
        h.Service.ProtectedStore = store;
        var clock = new ManualRegionTime();
        await using var runtime = new RegionRuntime(timeProvider: clock, automaticTimers: false);
        using var map = new MapRegion(runtime, Key, h.Service, default, []);
        var links = new RegionConnections(map, h.Service, 1);
        var conn = new FakeClientChannel();
        var next = new ClientSession(conn);
        Task retired;
        try
        {
            Assert.Equal(Admission.Accepted, await map.SubmitAsync(Block(ann)));
            await store.Started.Task.WaitAsync(Timeout);
            Assert.Equal(Admission.Accepted, await map.SubmitAsync(BatchItem.ClientDisconnected(ann)));
            var connect = MapTestHarness.ConnectReq(1, 1, 9);
            Assert.Equal(Admission.Accepted, await map.SubmitAsync(BatchItem.ClientPacket(next, connect)));
            retired = links.SendAsync(BatchItem.WorldDisconnected()).AsTask();
            var observed = Signal();
            using var observer = map.Loop.Schedule(TimeSpan.Zero, _ =>
            {
                observed.SetResult();
                return ValueTask.CompletedTask;
            });
            runtime.Pulse();
            await observed.Task.WaitAsync(Timeout);
            Assert.Same(ann, h.State.FindByChar(1));
            Assert.False(conn.Closed);
            Assert.Equal(EnterState.Connected, next.State);
            Assert.False(retired.IsCompleted);
            Assert.True(h.Service.WorldReady);
        }
        finally { store.Commit.TrySetResult(); }
        await retired.WaitAsync(Timeout);
        await runtime.StopAsync().WaitAsync(Timeout);
        Assert.False(h.Service.WorldReady);
        Assert.Same(next, h.State.FindByChar(1));
        Assert.False(conn.Closed);
        Assert.Equal(EnterState.Disconnected, ann.State);
        Assert.Equal(EnterState.Entering, next.State);
    }

    [Fact]
    public async Task StopPreservesADueTickAndDisconnectButDoesNotStartLaterTicks()
    {
        var h = new MapTestHarness();
        await h.Service.OnWorldConnectedAsync();
        var (ann, _) = await h.EnterAsync(1, 1, 1, "Ann");
        var clock = new ManualRegionTime();
        using var stopping = new CancellationTokenSource();
        await using var runtime = new RegionRuntime(timeProvider: clock, automaticTimers: false);
        using var map = new MapRegion(runtime, Key, h.Service, stopping.Token, []);
        using var freeze = stopping.Token.Register(runtime.CompleteTimers);
        var release = Signal();
        try
        {
            Assert.Equal(Admission.Accepted, map.Loop.TryPost(async _ => await release.Task.WaitAsync(Timeout)));
            clock.Advance(TimeSpan.FromMilliseconds(1500));
            stopping.Cancel();
            Assert.Equal(Admission.Accepted, await map.SubmitAsync(BatchItem.ClientDisconnected(ann)));
            clock.Advance(TimeSpan.FromSeconds(2));
            runtime.Pulse();
        }
        finally { release.SetResult(); }
        await Marker(map.Loop);
        clock.Advance(TimeSpan.FromSeconds(5));
        runtime.Pulse();
        await runtime.StopAsync().WaitAsync(Timeout);
        Assert.Equal(1000u, h.Service.NowMs);
        Assert.Equal(EnterState.Disconnected, ann.State);
        Assert.False(h.Service.WorldReady);
        Assert.False(h.World.Has(Msg.MW_CLOSECHAR_ACK));
        Assert.Equal(0, map.Loop.Stats.Timers);
    }

    private sealed class FailingChannel : IClientChannel
    {
        public System.Net.IPEndPoint? RemoteEndPoint => null;
        public void Send(byte[] packet) => throw new InvalidOperationException("failed dispatch");
        public void Send(PacketWriter writer) => throw new InvalidOperationException("failed dispatch");
        public void Close() { }
    }

    [Fact]
    public async Task UnexpectedHandlerFailureQuarantinesTheMapAndPreventsCleanShutdown()
    {
        var h = new MapTestHarness();
        var player = new ClientSession(new FailingChannel())
        {
            CharId = 12, IsMain = true, State = EnterState.InGame,
            Char = new Character { CharId = 12, Name = "Hero" }
        };
        h.State.Register(player);
        var runtime = new RegionRuntime(automaticTimers: false);
        using var map = new MapRegion(runtime, Key, h.Service, default, []);
        Assert.Equal(Admission.Accepted, await map.SubmitAsync(Block(player, "")));
        var failure = await map.Loop.Faulted.WaitAsync(Timeout);
        Assert.Equal("failed dispatch", failure.Message);
        Assert.Equal(Admission.Faulted, await map.SubmitAsync(BatchItem.ClientDisconnected(player)));
        await Assert.ThrowsAsync<AggregateException>(() => runtime.StopAsync().WaitAsync(Timeout));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task DelayedInsertDoesNotStopAMoveOrTimerAndCompletesBeforeTransferAndLogout(int workers)
    {
        var h = new MapTestHarness();
        var (ann, client) = await h.EnterAsync(1, 1, 1, "Ann", x: 100, z: 100);
        var (bob, _) = await h.EnterAsync(2, 2, 2, "Bob", x: 102, z: 100);
        var store = new DelayedStore();
        h.Service.ProtectedStore = store;
        client.Clear();
        h.World.Clear();

        var clock = new ManualRegionTime();
        await using var runtime = new RegionRuntime(new RegionLimits
        {
            Workers = workers, MaxItems = 3, MaxCompletions = 1, MaxDisconnects = 1
        }, clock, automaticTimers: false);
        using var map = new MapRegion(runtime, Key, h.Service, default, []);
        Assert.Throws<InvalidOperationException>(() =>
            new MapRegion(runtime, Key with { Name = "duplicate" }, h.Service, default, []));
        var release = Signal();
        var held = Signal();
        try
        {
            Assert.Equal(Admission.Accepted, await map.SubmitAsync(Block(ann)));
            await store.Started.Task.WaitAsync(Timeout);
            Assert.Equal((1u, "Bob", (byte)1), store.Request);
            Assert.Equal(Admission.Accepted, await map.Loop.PostAsync(async turn =>
            {
                held.SetResult();
                await release.Task.WaitAsync(Timeout);
            }));
            await held.Task.WaitAsync(Timeout);
            Assert.Equal(Admission.Accepted, await map.SubmitAsync(Transfer(ann)));
            var move = MapTestHarness.MoveReq(0, 103, 0, 100, 90, 2, action: 3);
            Assert.Equal(Admission.Accepted, await map.SubmitAsync(BatchItem.ClientPacket(bob, move)));
            Assert.Equal(Admission.Full, map.Loop.TryPost(_ => ValueTask.CompletedTask));
            Assert.Equal(Admission.Accepted, await map.SubmitAsync(BatchItem.ClientDisconnected(ann)));
            clock.Advance(TimeSpan.FromSeconds(1));
            runtime.Pulse();
            Assert.Equal((3, 1, 1), (map.Loop.Stats.Items, map.Loop.Stats.Reservations, map.Loop.Stats.Disconnects));
            release.SetResult();

            await Marker(map.Loop);
            Assert.Equal(103f, bob.Char!.PosX);
            Assert.Equal(1000u, h.Service.NowMs);
            Assert.True(h.State.IsActiveMain(ann));
            Assert.Empty(ann.Char!.Protected);
            Assert.False(client.Has(Msg.CS_PROTECTEDADD_ACK));
            Assert.False(h.World.Has(Msg.MW_TELEPORT_ACK));
            Assert.False(runtime.StopAsync().IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            store.Commit.TrySetResult();
        }
        await runtime.StopAsync().WaitAsync(Timeout);
        Assert.Equal(1, store.Attempts);
        Assert.Equal(EnterState.Disconnected, ann.State);
        Assert.Null(h.State.FindByChar(ann.CharId));
        Assert.Same(bob, h.State.FindByChar(bob.CharId));
        var ack = new PacketReader(Assert.Single(client.WithId(Msg.CS_PROTECTEDADD_ACK)));
        Assert.Equal(((byte)0, 2u, "Bob", (byte)1),
            (ack.ReadByte(), ack.ReadUInt32(), ack.ReadString(), ack.ReadByte()));
        Assert.Equal(new[] { Msg.MW_PROTECTEDCHECK_ACK, Msg.MW_TELEPORT_ACK },
            h.World.Sent.Select(p => PacketHeader.ReadId(p))
                .Where(id => id is Msg.MW_PROTECTEDCHECK_ACK or Msg.MW_TELEPORT_ACK));
        var stats = map.Loop.Stats;
        Assert.Equal((1, 0, 0, 0, 1L), (stats.PeakConcurrency, stats.Items, stats.Reservations, stats.Disconnects, stats.Rejected));
    }

    [Fact]
    public async Task SaturatedCompletionLaneRejectsBeforeCallingStoreAndUnknownResultIsNotRetried()
    {
        var h = new MapTestHarness();
        var (ann, a) = await h.EnterAsync(1, 1, 1, "Ann");
        var (bob, b) = await h.EnterAsync(2, 2, 2, "Bob");
        var store = new DelayedStore();
        h.Service.ProtectedStore = store;
        await using var runtime = new RegionRuntime(new RegionLimits { MaxCompletions = 1 }, automaticTimers: false);
        using var map = new MapRegion(runtime, Key, h.Service, default, []);
        try
        {
            Assert.Equal(Admission.Accepted, await map.SubmitAsync(Block(ann)));
            await store.Started.Task.WaitAsync(Timeout);
            Assert.Equal(Admission.Accepted, await map.SubmitAsync(Block(bob, "Ann")));
            await Marker(map.Loop);
            Assert.Equal(3, new PacketReader(Assert.Single(b.WithId(Msg.CS_PROTECTEDADD_ACK))).ReadByte());
            Assert.Equal(1, store.Attempts);
        }
        finally { store.Commit.TrySetException(new IOException("unknown commit")); }

        await runtime.StopAsync().WaitAsync(Timeout);
        Assert.NotEqual(0, new PacketReader(Assert.Single(a.WithId(Msg.CS_PROTECTEDADD_ACK))).ReadByte());
        Assert.False(h.World.Has(Msg.MW_PROTECTEDCHECK_ACK));
        Assert.Empty(ann.Char!.Protected);
        Assert.Empty(bob.Char!.Protected);
        Assert.Equal(1, store.Attempts);
        Assert.Equal(0, map.Loop.Stats.Reservations);
    }

    [Fact]
    public async Task SuccessfulResultForAnOldOccurrenceCannotChangeAReplacement()
    {
        var h = new MapTestHarness();
        var (ann, client) = await h.EnterAsync(1, 1, 1, "Ann");
        var store = new DelayedStore();
        h.Service.ProtectedStore = store;
        await using var runtime = new RegionRuntime(automaticTimers: false);
        using var map = new MapRegion(runtime, Key, h.Service, default, []);
        ClientSession? replacement = null;
        try
        {
            Assert.Equal(Admission.Accepted, await map.SubmitAsync(Block(ann)));
            await store.Started.Task.WaitAsync(Timeout);
            Assert.Equal(Admission.Accepted, await map.Loop.PostAsync(async turn =>
            {
                // Simulate administrative invalidation of the old session during I/O.
                await h.Service.OnClientDisconnectAsync(ann);
                (replacement, _) = await h.EnterAsync(1, 1, 99, "Ann");
            }));
            await Marker(map.Loop);
        }
        finally { store.Commit.TrySetResult(); }
        await runtime.StopAsync().WaitAsync(Timeout);
        Assert.True(h.State.IsActiveMain(replacement!));
        Assert.Empty(replacement!.Char!.Protected);
        Assert.False(client.Has(Msg.CS_PROTECTEDADD_ACK));
        Assert.False(h.World.Has(Msg.MW_PROTECTEDCHECK_ACK));
        Assert.Equal(0, map.Loop.Stats.Reservations);
    }
}
