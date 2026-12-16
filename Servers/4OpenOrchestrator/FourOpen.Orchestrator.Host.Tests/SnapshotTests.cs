using FourOpen.Orchestrator.Contracts.V2;
using FourOpen.Orchestrator.Core;
using FourOpen.Orchestrator.Core.Control;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed class SnapshotTests
{
    private readonly Guid _epoch = Guid.NewGuid();
    private Snapshot Frame(long sample, params Service[] services) =>
        new(new(_epoch, 0), new(false, 1), [], [], [], services, new(_epoch, sample, [], []));
    private static Service Node(byte type, uint status = 4) =>
        new((uint)(type * 256 + 1), 0, type, 1, 0, "Test", status, "Connected");

    [Fact]
    public void ChangesMatchPreviousV2RulesForIdenticalInputs()
    {
        // Independent reference for the 0.3.1 cursor rules. Compare both calculations
        // without opening another mailbox, dispatching a command or writing any data.
        var random = new Random(32);
        Snapshot? previous = null;
        long cursor = 0;
        for (int i = 1; i <= 500; i++)
        {
            var services = new byte[] { 2, 3, 4, 5, 7 }.Where(_ => random.Next(5) != 0)
                .Select(type => Node(type, random.Next(3) == 0 ? 1u : 4u)).ToArray();
            var sample = Frame(i, services) with
            {
                AutoStart = new(i % 14 < 7, i / 7),
                Machines = i % 19 == 0 ? [new(1, "lab")] : [],
                Groups = i % 23 == 0 ? [new(1, "group")] : [],
                ServiceTypes = i % 29 == 0 ? [new(1, "service")] : []
            };
            bool reset = previous != null &&
                (previous.Services.Select(s => s.Id).Except(services.Select(s => s.Id)).Any() ||
                 !previous.Machines.SequenceEqual(sample.Machines) || !previous.Groups.SequenceEqual(sample.Groups) ||
                 !previous.ServiceTypes.SequenceEqual(sample.ServiceTypes));
            var changes = new List<ServiceChange>();
            if (reset) cursor++;
            else if (previous != null)
                foreach (var item in services)
                    if (previous.Services.SingleOrDefault(x => x.Id == item.Id) != item)
                        changes.Add(new(new(_epoch, ++cursor), item));
            AutoStartChange? auto = previous != null && previous.AutoStart != sample.AutoStart
                ? new(new(_epoch, ++cursor), sample.AutoStart) : null;

            var batch = SnapshotBatch.Compare(previous, sample, 0);
            Assert.Equal(new Cursor(_epoch, cursor), batch.State.Cursor);
            Assert.Equal(reset, batch.TopologyChanged);
            Assert.Equal(changes, batch.Changes);
            Assert.Equal(auto, batch.AutoStart);
            Assert.Same(sample.Latest, batch.State.Latest);
            previous = batch.State;
        }
    }

    [Fact]
    public async Task CaptureContinuesWithoutDatabaseOrSubscriberAndOnlyLatestSampleWaits()
    {
        var mailbox = new ControlMailbox();
        var driver = new ServicePlanTests.Driver();
        var options = Options.Create(new ControlServerOptions());
        using var worker = new ControlWorker(options, NullLoggerFactory.Instance, driver, driver, null!, mailbox: mailbox);
        using var projection = new Projection(mailbox, options, NullLogger<Projection>.Instance,
            new(Options.Create(new PolicyOptions())));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        projection.Committed(new(false, 1));
        var ready = mailbox.WaitForStartupAsync(ct);
        Assert.False(ready.IsCompleted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => mailbox.ExecuteAsync(_ => true, ct));
        await worker.StartAsync(ct);
        try
        {
            await ready;
            await projection.Collect(ct);
            var first = projection.Current!;
            for (int i = 2; i <= 20; i++)
            {
                projection.Committed(new(true, i));
                await projection.Collect(ct);
            }
            Assert.Equal(1, first.AutoStart.SettingsRevision);
            Assert.Equal(20, projection.Current!.Latest.SampleSequence);
            Assert.Equal(19, projection.Current.Cursor.Sequence);
            Assert.Equal(19, projection.Current.Latest.Observation!.TopologySequence);
            Assert.True(projection.Feed.TryRead(out var latest));
            Assert.Same(projection.Current, latest.State);
            Assert.False(projection.Feed.TryRead(out _));
        }
        finally { await worker.StopAsync(ct); }
    }

    private sealed class Receiver : IClientProxy
    {
        public readonly List<object> Events = [];
        public bool Stalled;
        public async Task SendCoreAsync(string method, object?[] args, CancellationToken token = default)
        {
            if (Stalled) await Task.Delay(Timeout.Infinite, token);
            Events.Add(Assert.Single(args)!);
        }
    }

    [Fact]
    public async Task DelayedSubscriberDoesNotBlockHealthyOneOrRetainAccess()
    {
        var slow = new Receiver { Stalled = true };
        var fast = new Receiver();
        var delivery = new SnapshotDelivery(id => id == "slow" ? slow : fast);
        var first = SnapshotBatch.Compare(null, Frame(1, Node(5)), 0);
        var sending = delivery.Send(first, true, ["slow", "fast"], [], false, default);
        Assert.Same(first.State.Latest, Assert.Single(fast.Events));
        Assert.False(await sending);
        slow.Stalled = false;
        var next = SnapshotBatch.Compare(first.State, Frame(2, Node(5, 1)), 0);
        Assert.True(await delivery.Send(next, true, ["fast", "slow"], [], false, default));
        Assert.IsType<ServiceChange>(fast.Events[1]);
        Assert.IsType<ResetNotice>(slow.Events[0]);
        Assert.IsType<Telemetry>(slow.Events[1]);
        var end = Guid.NewGuid();
        var last = SnapshotBatch.Compare(next.State, Frame(3, Node(5)), 0);
        Assert.True(await delivery.Send(last, true, ["fast"], [("slow", end)], false, default));
        Assert.Equal(new EndNotice(end, "AccessRevoked"), slow.Events[2]);
        Assert.Equal(3, slow.Events.Count);
    }

    [Fact]
    public async Task MissingStateRequiresSnapshotButSampleGapsAloneDoNot()
    {
        var sink = new Receiver();
        var delivery = new SnapshotDelivery(_ => sink);
        Task<bool> Send(SnapshotBatch batch, bool valid = true) => delivery.Send(batch, valid, ["a"], [], false, default);
        var first = SnapshotBatch.Compare(null, Frame(1, Node(5)), 0);
        await Send(first);
        var coalesced = SnapshotBatch.Compare(first.State, Frame(8, Node(5)), 0);
        await Send(coalesced);
        Assert.All(sink.Events, x => Assert.IsType<Telemetry>(x));
        var removed = SnapshotBatch.Compare(coalesced.State, Frame(9), 0);
        var restored = SnapshotBatch.Compare(removed.State, Frame(10, Node(5)), 0);
        await Send(restored);
        Assert.Equal(new ResetNotice(_epoch, "SequenceGap"), sink.Events[2]);
        Assert.Equal(4, sink.Events.Count);
        var stale = SnapshotBatch.Compare(restored.State, Frame(11, Node(5)), 0);
        Assert.False(await Send(stale, false));
        Assert.Equal(4, sink.Events.Count);
        var fresh = SnapshotBatch.Compare(stale.State, Frame(12, Node(5)), 0);
        await Send(fresh);
        Assert.Equal(new ResetNotice(_epoch, "RefreshInterrupted"), sink.Events[4]);
        Assert.Same(fresh.State.Latest, sink.Events[5]);
    }
}
