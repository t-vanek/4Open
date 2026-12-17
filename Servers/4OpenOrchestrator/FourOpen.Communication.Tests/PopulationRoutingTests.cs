using System.Text.Json;
using FourOpen.Communication.GameHost;
using FourOpen.Game;
using FourOpen.Game.Host;
using FourOpen.Game.Modules;
using FourOpen.Game.Population;
using FourOpen.Game.Runtime;

namespace FourOpen.Communication.Tests;

public sealed class PopulationRoutingTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(1);
    private static readonly GameScope Scope = new("lab", "europe");
    private static readonly PeerIdentity Writer = new(Scope, PeerRole.GameHost, "host-a");
    private static readonly PeerIdentity Service = new(Scope, PeerRole.Population, "population");
    private static readonly EntitySpace Map = new(1, 2, 3, 4, Scope.World, Scope.Environment);
    private static readonly RegionAssignment West = new("west", Writer.Id, 5);
    private const long Layout = 6, Revision = 17;
    private static RegionPopulationSample Sample => new(Map, Layout, West, 2, Now, 7);

    private static PopulationDirectory Directory()
    {
        var directory = new PopulationDirectory(Map, TimeSpan.FromSeconds(15));
        Assert.True(directory.ApplyLayout(Layout, [West]));
        return directory;
    }

    private static GameEnvelope Frame(RegionPopulationSample sample, long step = 9) =>
        PopulationReceiver.Create(sample, step, Writer, Service, Revision, Now.AddSeconds(30));

    [Fact]
    public async Task ClosedRegionStepPublishesAnAbsoluteCountDirectlyToPopulation()
    {
        await using var runtime = new RegionRuntime(automaticTimers: false);
        var region = runtime.AddRegion(new RegionKey(Map, West.Region, West.Generation));
        using var modules = new ModuleHost();
        modules.RegisterStatic(new PopulationReporter());
        int activePlayers = 0;
        long step = 0;
        for (int i = 0; i < 2; i++)
            Assert.Equal(Admission.Accepted, region.TryPost(turn =>
            {
                activePlayers++;
                step = turn.Step;
                return ValueTask.CompletedTask;
            }, generation: West.Generation));
        await runtime.StopAsync();

        var count = Assert.IsType<PopulationCommand>(modules.CloseStep(5_000, activePlayers));
        var sample = new RegionPopulationSample(region.Key.Scope, Layout, West, count.Sequence, Now, count.ActivePlayers);
        var frame = GameWire.Decode(GameWire.Encode(Frame(sample, step)));
        Assert.Equal(2, frame.Version);
        Assert.Equal("population.region-sample", frame.Kind);
        Assert.Equal(1, frame.PayloadVersion);
        Assert.Equal(2, frame.Step);
        Assert.Equal(1, frame.Sequence);
        Assert.Equal(West.Generation, frame.Generation);
        Assert.Equal(Revision, frame.AssignmentRevision);
        Assert.Null(frame.OperationId);
        Assert.Equal(sample, GameWire.ReadPayload<RegionPopulationSample>(frame));

        var directory = Directory();
        var receiver = new PopulationReceiver(directory);
        Assert.True(receiver.TryAccept(frame, Writer, Service, Revision, West, Now));
        Assert.Equal(new PopulationSnapshot(PopulationStatus.Complete, 2, 1, 1, TimeSpan.Zero), directory.Read(Now));
        Assert.False(receiver.TryAccept(frame, Writer, Service, Revision, West, Now));
        Assert.Throws<InvalidDataException>(() => PopulationReceiver.Create(sample, step, Writer,
            new PeerIdentity(Scope, PeerRole.Agent, "agent"), Revision, frame.Deadline));
    }

    [Fact]
    public void AuthenticatedPeersAndCurrentAssignmentComeFromOutsideTheMessage()
    {
        var directory = Directory();
        var receiver = new PopulationReceiver(directory);
        var frame = Frame(Sample);
        var other = Writer with { Id = "host-b" };
        Assert.False(receiver.TryAccept(frame, other, Service, Revision, West, Now));
        Assert.False(receiver.TryAccept(frame with { Source = other }, other, Service, Revision, West, Now));
        Assert.False(receiver.TryAccept(frame, Writer, Service with { Id = "elsewhere" }, Revision, West, Now));
        Assert.False(receiver.TryAccept(frame, Writer, Service, Revision + 1, West, Now));
        Assert.False(receiver.TryAccept(frame, Writer, Service, Revision, West with { Owner = other.Id }, Now));
        foreach (var scope in new[] { Scope with { World = "asia" }, Scope with { Environment = "prod" } })
        {
            var source = Writer with { Scope = scope };
            var target = Service with { Scope = scope };
            Assert.False(receiver.TryAccept(frame with { Source = source, Target = target },
                source, target, Revision, West, Now));
        }

        // Even a valid management frame carrying sample-shaped JSON has no data route.
        var orchestrator = new PeerIdentity(Scope, PeerRole.Orchestrator, "orchestrator");
        var agent = new PeerIdentity(Scope, PeerRole.Agent, "agent");
        var command = frame with { Kind = "host.restart", Source = orchestrator, Target = agent,
            OperationId = Guid.NewGuid(), Sequence = null, Step = null };
        GameWire.Validate(command, orchestrator, agent, Now);
        Assert.False(receiver.TryAccept(command, orchestrator, agent, Revision, West, Now));
        Assert.Equal(PopulationStatus.Empty, directory.Read(Now).Status);
        Assert.True(receiver.TryAccept(frame, Writer, Service, Revision, West, Now));
    }

    [Fact]
    public void ConflictingPayloadAndExpiredMetadataCannotAdvanceTheRegion()
    {
        var directory = Directory();
        var receiver = new PopulationReceiver(directory);
        var frame = Frame(Sample);
        bool Accept(GameEnvelope candidate) => receiver.TryAccept(candidate, Writer, Service, Revision, West, Now);
        Assert.False(Accept(frame with { Deadline = Now }));
        Assert.False(Accept(frame with { Generation = West.Generation + 1 }));
        Assert.False(Accept(frame with { Sequence = Sample.Sequence + 1 }));
        Assert.False(Accept(frame with { Step = 0 }));
        Assert.False(Accept(frame with { Payload = JsonSerializer.SerializeToElement(new { Count = 7 }) }));
        foreach (var changed in new[]
        {
            Sample with { Scope = Map with { GroupId = 8 } }, Sample with { Scope = Map with { Channel = 8 } },
            Sample with { Scope = Map with { MapId = 8 } }, Sample with { Scope = Map with { InstanceId = 8 } },
            Sample with { Assignment = West with { Region = "east" } },
            Sample with { Assignment = West with { Generation = 6 } },
            Sample with { Layout = Revision }, Sample with { ObservedAt = Now.AddSeconds(-15) },
            Sample with { ObservedAt = Now.AddTicks(1) }, Sample with { ActivePlayers = -1 }
        })
            Assert.False(Accept(frame with { Payload = JsonSerializer.SerializeToElement(changed) }));
        Assert.Equal(PopulationStatus.Empty, directory.Read(Now).Status);
        Assert.True(Accept(frame));
    }

    [Fact]
    public void OnlyANewGenerationRestartsStepAndSequenceAfterExpiry()
    {
        var directory = Directory();
        var receiver = new PopulationReceiver(directory);
        Assert.True(receiver.TryAccept(Frame(Sample), Writer, Service, Revision, West, Now));
        var later = Now.AddSeconds(15);
        Assert.Null(directory.Read(later).KnownPlayers);
        var fresh = Sample with { ObservedAt = later, ActivePlayers = 4 };
        bool Accept(GameEnvelope frame) => receiver.TryAccept(frame, Writer, Service, Revision, West, later);
        Assert.False(Accept(Frame(fresh, 12)));
        Assert.False(Accept(Frame(fresh with { Sequence = 1 }, 12)));
        fresh = fresh with { Sequence = 5 }; // replaceable absolute samples can skip reports
        Assert.False(Accept(Frame(fresh, 8)));
        Assert.False(Accept(Frame(fresh, 9)));
        Assert.True(Accept(Frame(fresh, 10)));
        Assert.Equal(4, directory.Read(later).KnownPlayers);

        var successor = West with { Generation = West.Generation + 1 };
        Assert.True(directory.ApplyLayout(Layout + 1, [successor]));
        Assert.False(Accept(Frame(fresh with { Sequence = 6 }, 11)));
        var restarted = fresh with { Layout = Layout + 1, Assignment = successor, Sequence = 1, ActivePlayers = 0 };
        var first = PopulationReceiver.Create(restarted, 1, Writer, Service, Revision + 1, later.AddSeconds(5));
        Assert.True(receiver.TryAccept(first, Writer, Service, Revision + 1, successor, later));
        Assert.Equal(0, directory.Read(later).KnownPlayers);
    }
}
