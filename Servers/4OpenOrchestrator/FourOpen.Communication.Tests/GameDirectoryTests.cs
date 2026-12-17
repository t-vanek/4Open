using FourOpen.Communication.GameHost;

namespace FourOpen.Communication.Tests;

public sealed class GameDirectoryTests
{
    // Keep UTC fixed to distinguish the session lease from a message's UTC deadline.
    private sealed class Clock : TimeProvider
    {
        public long Milliseconds;
        public override long TimestampFrequency => 1_000;
        public override long GetTimestamp() => Milliseconds;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;
    }

    private const Capability Both = Capability.Simulation | Capability.Restart;
    private static readonly GameScope Scope = new("lab", "europe");
    private static readonly PeerIdentity Controller = new(Scope, PeerRole.Orchestrator, "control");
    private static readonly NodeGrant A = new("node-a", "agent-a"), B = new("node-b", "agent-b");
    private static readonly ServiceGrant Host = new("host-a", A.NodeId, PeerRole.GameHost, new('A', 64), Both);
    private static readonly ServiceGrant Other = Host with { ServiceId = "host-b", NodeId = B.NodeId };
    private static readonly ServiceGrant Population = new("population", A.NodeId, PeerRole.Population,
        new('B', 64), Capability.Population);

    private readonly Clock _time = new();
    private readonly GameDirectory _directory;
    private readonly AgentSession _link;

    public GameDirectoryTests()
    {
        _directory = new(Controller, 7, [A, B], [Other, Population, Host], _time);
        _link = Open(A);
    }

    private AgentSession Open(NodeGrant node) =>
        _directory.Open(new(Scope, PeerRole.Agent, node.AgentId), node.NodeId, Guid.NewGuid());

    private static ServiceObservation Running(ServiceGrant grant, char container = 'a', long generation = 3)
    {
        var hello = new ServiceHello(new(Scope, grant.Role, grant.ServiceId), Guid.NewGuid(), generation, grant.Allowed);
        return new(grant.ServiceId, new(container, 64), grant.Digest, hello.Generation, hello.ProcessId, true, true, hello);
    }

    private static GameEnvelope Frame(AgentSession link, long sequence, ServiceObservation[] entries,
        bool delta = false, string[]? removed = null)
    {
        var report = new DirectoryReport(link.BootId, link.SessionId, entries, removed ?? []);
        var frame = new GameEnvelope(GameWire.Version, delta ? "directory.delta" : "directory.snapshot", 1,
            link.Agent, Controller, Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UnixEpoch.AddSeconds(30),
            7, GameWire.WritePayload(report), Sequence: sequence);
        return GameWire.Decode(GameWire.Encode(frame));
    }

    [Fact]
    public void EmptyNodeCanGainServicesButOnlyApprovedAndOfferedCapabilitiesAreRoutable()
    {
        Assert.Equal(DirectoryUpdate.Accepted, _directory.Apply(_link, Frame(_link, 1, [])));
        Assert.Empty(_directory.Discover(Capability.Simulation));
        var host = Running(Host with { Allowed = Capability.Simulation });
        var foreign = Running(Host with { ServiceId = "unassigned" }, 'b');
        Assert.Equal(DirectoryUpdate.Accepted, _directory.Apply(_link,
            Frame(_link, 2, [host, foreign, Running(Population, 'c')], delta: true)));
        var route = Assert.Single(_directory.Discover(Capability.Simulation));
        Assert.Equal(new ServiceRoute(_link, 7, host.Hello!.Identity, host.ContainerId, host.Digest, 3,
            host.ProcessId, Capability.Simulation), route);
        Assert.Empty(_directory.Discover(Capability.Restart));
        Assert.Equal(Population.ServiceId, Assert.Single(_directory.Discover(Capability.Population)).Service.Id);
        Assert.Throws<ArgumentOutOfRangeException>(() => _directory.Discover(Both));
    }

    [Fact]
    public void AdvertisingRestartCannotExpandASimulationOnlyGrant()
    {
        var directory = new GameDirectory(Controller, 7, [A], [Host with { Allowed = Capability.Simulation }], _time);
        var link = directory.Open(_link.Agent, A.NodeId, _link.BootId);
        Assert.Equal(DirectoryUpdate.Accepted, directory.Apply(link, Frame(link, 1, [Running(Host)])));
        Assert.Equal(Capability.Simulation, Assert.Single(directory.Discover(Capability.Simulation)).Capabilities);
        Assert.Empty(directory.Discover(Capability.Restart));
    }

    [Fact]
    public void TheServiceLimitAppliesPerNode()
    {
        var grants = Enumerable.Range(1, 64).Select(i => Host with { ServiceId = $"host-{i}" }).ToArray();
        _ = new GameDirectory(Controller, 7, [A, B], [.. grants, Other]);
        Assert.Throws<InvalidDataException>(() => new GameDirectory(Controller, 7, [A, B], [.. grants, Host]));
    }

    [Fact]
    public void OnlyAnAcceptedReportRenewsTheLeaseAndExpiryRequiresANewSession()
    {
        var host = Running(Host);
        Assert.Equal(DirectoryUpdate.Accepted, _directory.Apply(_link, Frame(_link, 1, [host])));
        _time.Milliseconds = 9_000;
        Assert.Equal(DirectoryUpdate.Accepted, _directory.Apply(_link, Frame(_link, 2, [host], delta: true)));
        _time.Milliseconds = 18_999;
        Assert.Equal(DirectoryUpdate.Stale, _directory.Apply(_link, Frame(_link, 2, [])));
        Assert.Single(_directory.Discover(Capability.Restart));
        _time.Milliseconds++;
        Assert.Empty(_directory.Discover(Capability.Restart));
        Assert.Equal(DirectoryUpdate.Expired, _directory.Apply(_link, Frame(_link, 3, [host])));
        var next = Open(A);
        Assert.Equal(DirectoryUpdate.Accepted, _directory.Apply(next, Frame(next, 1, [host])));
        Assert.Equal(next, Assert.Single(_directory.Discover(Capability.Restart)).Link);
    }

    [Theory]
    [InlineData(30, 10_000)]
    [InlineData(3, 3_000)]
    public void AgentHeartbeatDoesNotExtendServiceRegistration(int remaining, int expiresMs)
    {
        var host = Running(Host);
        var report = Frame(_link, 1, [host]) with { Deadline = DateTimeOffset.UnixEpoch.AddSeconds(remaining) };
        Assert.Equal(DirectoryUpdate.Accepted, _directory.Apply(_link, report));
        _time.Milliseconds = expiresMs - 1;
        Assert.Equal(DirectoryUpdate.Accepted, _directory.Apply(_link, Frame(_link, 2, [], delta: true)));
        Assert.Single(_directory.Discover(Capability.Restart));
        _time.Milliseconds++;
        Assert.Empty(_directory.Discover(Capability.Restart));
        Assert.Equal(DirectoryUpdate.Accepted, _directory.Apply(_link, Frame(_link, 3, [host], delta: true)));
        Assert.Single(_directory.Discover(Capability.Restart));
    }

    [Fact]
    public void ReconnectFencesOldMessagesAndLateCloseEvenWhenTheAgentDidNotReboot()
    {
        var host = Running(Host);
        Assert.Equal(DirectoryUpdate.Accepted, _directory.Apply(_link, Frame(_link, 8, [host])));
        var next = _directory.Open(_link.Agent, _link.NodeId, _link.BootId);
        Assert.NotEqual(_link.SessionId, next.SessionId);
        Assert.Empty(_directory.Discover(Capability.Restart));
        Assert.Equal(DirectoryUpdate.Stale, _directory.Apply(next, Frame(_link, 9, [host])));
        Assert.Equal(DirectoryUpdate.Stale, _directory.Apply(next, Frame(next with { BootId = Guid.NewGuid() }, 1, [host])));
        Assert.Equal(DirectoryUpdate.SnapshotRequired, _directory.Apply(next, Frame(next, 1, [host], delta: true)));
        Assert.Equal(DirectoryUpdate.Accepted, _directory.Apply(next, Frame(next, 1, [host])));
        _directory.Close(_link);
        Assert.Equal(DirectoryUpdate.Stale, _directory.Apply(_link, Frame(_link, 10, [])));
        Assert.Equal(next, Assert.Single(_directory.Discover(Capability.Restart)).Link);
        _directory.Close(next);
        Assert.Empty(_directory.Discover(Capability.Restart));
    }

    [Fact]
    public void SequenceGapRequiresAFullSnapshotAtOrBeyondTheMissingRevision()
    {
        var host = Running(Host);
        Assert.Equal(DirectoryUpdate.Accepted, _directory.Apply(_link, Frame(_link, 4, [host])));
        Assert.Equal(DirectoryUpdate.SnapshotRequired, _directory.Apply(_link, Frame(_link, 6, [], delta: true)));
        Assert.Equal(DirectoryUpdate.Stale, _directory.Apply(_link, Frame(_link, 5, [host])));
        Assert.Empty(_directory.Discover(Capability.Simulation));
        Assert.Equal(DirectoryUpdate.SnapshotRequired, _directory.Apply(_link, Frame(_link, 7, [host], delta: true)));
        Assert.Empty(_directory.Discover(Capability.Simulation));
        Assert.Equal(DirectoryUpdate.Accepted, _directory.Apply(_link, Frame(_link, 7, [host])));
        Assert.Single(_directory.Discover(Capability.Simulation));
        Assert.Equal(DirectoryUpdate.Accepted, _directory.Apply(_link, Frame(_link, 8, [], true, [Host.ServiceId])));
        Assert.Empty(_directory.Discover(Capability.Simulation));
    }

    [Fact]
    public void OnlyTheApprovedAgentAndAssignmentMayReportForThisWorld()
    {
        foreach (var scope in new[] { Scope with { World = "asia" }, Scope with { Environment = "live" } })
            Assert.Throws<InvalidDataException>(() => _directory.Open(_link.Agent with { Scope = scope }, A.NodeId, Guid.NewGuid()));
        Assert.Throws<InvalidDataException>(() => _directory.Open(_link.Agent, B.NodeId, Guid.NewGuid()));
        var frame = Frame(_link, 1, [Running(Host)]);
        Assert.Throws<InvalidDataException>(() => _directory.Apply(_link, frame with { AssignmentRevision = 8 }));
        Assert.Throws<InvalidDataException>(() => _directory.Apply(_link, frame with { Source = Open(B).Agent }));
        Assert.Equal(DirectoryUpdate.Accepted, _directory.Apply(_link, frame));
        Assert.Single(_directory.Discover(Capability.Restart));
    }

    [Fact]
    public void AServiceHelloCannotClaimAnotherProcessWorldRoleOrImage()
    {
        var host = Running(Host);
        var hello = host.Hello!;
        long sequence = 0;
        foreach (var entry in new[]
        {
            host with { Managed = false }, host with { Running = false }, host with { Digest = new('F', 64) },
            host with { Hello = null }, host with { Hello = hello with { ProcessId = Guid.NewGuid() } },
            host with { Hello = hello with { Generation = 2 } }, host with { Hello = hello with { Offered = (Capability)9 } },
            host with { Hello = hello with { Identity = hello.Identity with { Role = PeerRole.Population } } },
            host with { Hello = hello with { Identity = hello.Identity with { Scope = new("lab", "asia") } } }
        })
        {
            Assert.Equal(DirectoryUpdate.Accepted, _directory.Apply(_link, Frame(_link, ++sequence, [entry])));
            Assert.Empty(_directory.Discover(Capability.Simulation));
            Assert.Empty(_directory.Discover(Capability.Restart));
        }
        Assert.Equal(DirectoryUpdate.Accepted, _directory.Apply(_link, Frame(_link, ++sequence, [host])));
        Assert.Single(_directory.Discover(Capability.Restart));
    }

    [Theory]
    [InlineData("older")]
    [InlineData("same-process-next-generation")]
    [InlineData("process")]
    [InlineData("container")]
    public void ReplacingAnOccurrenceRequiresAHigherGeneration(string change)
    {
        var host = Running(Host);
        Assert.Equal(DirectoryUpdate.Accepted, _directory.Apply(_link, Frame(_link, 1, [host])));
        var next = host with
        {
            Generation = change switch { "older" => 2, "same-process-next-generation" => 4, _ => 3 },
            ProcessId = change == "process" ? Guid.NewGuid() : host.ProcessId,
            ContainerId = change == "container" ? new('b', 64) : host.ContainerId
        };
        next = next with { Hello = host.Hello! with { Generation = next.Generation, ProcessId = next.ProcessId } };
        Assert.Equal(DirectoryUpdate.Conflict, _directory.Apply(_link, Frame(_link, 2, [next], delta: true)));
        Assert.Empty(_directory.Discover(Capability.Restart));
        var replacement = Running(Host, 'b', generation: 4);
        Assert.Equal(DirectoryUpdate.Accepted, _directory.Apply(_link, Frame(_link, 3, [replacement])));
        Assert.Equal(replacement.ProcessId, Assert.Single(_directory.Discover(Capability.Restart)).ProcessId);
        var reopened = Open(A);
        Assert.Equal(DirectoryUpdate.Conflict, _directory.Apply(reopened, Frame(reopened, 1, [host])));
        Assert.Empty(_directory.Discover(Capability.Restart));
    }

    [Fact]
    public void ASecondNodeCannotTakeOverAnExistingIdentityOrSilentlyExpandTheTargetSet()
    {
        var second = Open(B);
        var host = Running(Host);
        var other = Running(Other, 'b');
        Assert.Equal(DirectoryUpdate.Accepted, _directory.Apply(_link, Frame(_link, 1, [host])));
        var original = _directory.Discover(Capability.Restart);
        Assert.Equal(DirectoryUpdate.Accepted, _directory.Apply(second, Frame(second, 1, [other])));
        Assert.Equal(new[] { "host-a", "host-b" }, _directory.Discover(Capability.Restart).Select(r => r.Service.Id));
        Assert.Equal(_link, Assert.Single(original).Link);
        Assert.Equal(DirectoryUpdate.Accepted, _directory.Apply(second, Frame(second, 2, [other, Running(Host, 'c')])));
        Assert.DoesNotContain(_directory.Discover(Capability.Restart), r => r.Service.Id == Host.ServiceId);
        Assert.Equal(DirectoryUpdate.Accepted, _directory.Apply(second, Frame(second, 3, [other])));
        Assert.Equal(original[0], _directory.Discover(Capability.Restart)[0]);
    }

    [Fact]
    public void InvalidAssignmentsAndConflictingInventoryNeverPublishAPartialRouteSet()
    {
        foreach (var invalid in new[] { Host with { NodeId = "unknown" }, Host with { Allowed = (Capability)8 },
                     Host with { Role = PeerRole.Agent }, Population with { Allowed = Capability.Restart } })
            Assert.Throws<InvalidDataException>(() => new GameDirectory(Controller, 7, [A], [invalid]));
        Assert.Throws<InvalidDataException>(() => new GameDirectory(Controller, 7, [A, B], [Host, Host]));
        var host = Running(Host);
        Assert.Equal(DirectoryUpdate.Conflict, _directory.Apply(_link, Frame(_link, 1, [host, Running(Population)])));
        Assert.Empty(_directory.Discover(Capability.Simulation));
        Assert.Equal(DirectoryUpdate.Accepted, _directory.Apply(_link, Frame(_link, 2, [host])));
        Assert.Equal(DirectoryUpdate.Conflict, _directory.Apply(_link, Frame(_link, 3, [host], true, [Host.ServiceId])));
        Assert.Empty(_directory.Discover(Capability.Restart));
    }
}
