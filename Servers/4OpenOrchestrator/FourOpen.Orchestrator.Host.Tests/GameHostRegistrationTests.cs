using FourOpen.Agent.Worker;
using FourOpen.Communication.GameHost;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed class GameHostRegistrationTests
{
    private sealed class Clock : TimeProvider
    {
        private TimeSpan _elapsed;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _elapsed.Ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch + _elapsed;
        public void Advance(int seconds) => _elapsed += TimeSpan.FromSeconds(seconds);
    }

    private const long Revision = 7;
    private static readonly GameScope Scope = new("lab", "europe");
    private static readonly PeerIdentity Controller = new(Scope, PeerRole.Orchestrator, "controller");
    private static readonly PeerIdentity Agent = new(Scope, PeerRole.Agent, "agent-a");
    private static readonly PeerIdentity Host = new(Scope, PeerRole.GameHost, "host-a");
    private static readonly PeerIdentity Population = new(Scope, PeerRole.Population, "population");
    private static readonly string Digest = new('A', 64);
    private readonly Clock _time = new();
    private readonly GameDirectory _directory;
    private readonly AgentSession _session;
    private readonly GameHostRegistration _registration;

    public GameHostRegistrationTests()
    {
        _directory = new(Controller, Revision, [new("node-a", Agent.Id)],
            [new(Host.Id, "node-a", Host.Role, Digest, Capability.Simulation),
             new(Population.Id, "node-a", Population.Role, Digest, Capability.Population)], _time);
        _session = _directory.Open(Agent, "node-a", Guid.NewGuid());
        _registration = new(_session, Controller, Revision, _time);
    }

    private static ServiceObservation Inventory(PeerIdentity service, char container = 'a') =>
        new(service.Id, new string(container, 64), Digest, 3, Guid.NewGuid(), true, true, null);

    private GameEnvelope Hello(PeerIdentity service, ServiceObservation entry, Capability offered = Capability.Simulation,
        long sequence = 1, AgentSession? session = null)
    {
        var hello = new ServiceHello(service, entry.ProcessId, entry.Generation, offered);
        return Wire(new(GameWire.Version, "service.hello", 1, service, Agent, Guid.NewGuid(), (session ?? _session).SessionId,
            _time.GetUtcNow().AddSeconds(30), Revision, GameWire.WritePayload(hello),
            Sequence: sequence, Generation: entry.Generation));
    }

    private static GameEnvelope Wire(GameEnvelope frame) => GameWire.Decode(GameWire.Encode(frame));
    private DirectoryUpdate Apply(GameEnvelope frame) => _directory.Apply(_session, Wire(frame));

    [Fact]
    public void EmptyNodePublishesOnlyAuthenticatedAndApprovedServicesOverSnapshotAndDeltas()
    {
        var snapshot = _registration.Report(1, true, [], []);
        Assert.Equal("directory.snapshot", snapshot.Kind);
        Assert.Equal(DirectoryUpdate.Accepted, Apply(snapshot));
        var host = Inventory(Host);
        var unknown = Inventory(Host with { Id = "foreign" }, 'e') with { Managed = false };
        Assert.Equal(DirectoryUpdate.Accepted, Apply(_registration.Report(2, false, [host, unknown], [])));
        Assert.Empty(_directory.Discover(Capability.Simulation));

        var hello = Hello(Host, host, Capability.Simulation | Capability.Restart);
        var registered = _registration.Register(Host, hello, host);
        Assert.Equal(host with { Hello = GameWire.ReadPayload<ServiceHello>(hello) }, registered);
        var population = Inventory(Population, 'b');
        var counter = _registration.Register(Population, Hello(Population, population, Capability.Population), population);
        var delta = _registration.Report(3, false, [registered, counter], [unknown.ServiceId]);
        Assert.Equal("directory.delta", delta.Kind);
        Assert.NotEqual(snapshot.MessageId, delta.MessageId);
        Assert.Equal(DirectoryUpdate.Accepted, Apply(delta));
        var route = Assert.Single(_directory.Discover(Capability.Simulation));
        Assert.Equal(new ServiceRoute(_session, Revision, Host, host.ContainerId, Digest, host.Generation,
            host.ProcessId, Capability.Simulation), route);
        Assert.Empty(_directory.Discover(Capability.Restart));
        Assert.Equal(Population, Assert.Single(_directory.Discover(Capability.Population)).Service);

        Assert.Equal(DirectoryUpdate.Accepted, Apply(_registration.Report(4, false, [], [Host.Id])));
        Assert.Empty(_directory.Discover(Capability.Simulation));
        Assert.Throws<InvalidDataException>(() => _registration.Report(5, false, [registered], []));
    }

    [Fact]
    public void RecheckPeerScopeEnvelopeRevisionAndTypedPayloadAtRegistration()
    {
        var entry = Inventory(Host);
        var frame = Hello(Host, entry);
        var hello = GameWire.ReadPayload<ServiceHello>(frame);
        void Reject(GameEnvelope bad) =>
            Assert.Throws<InvalidDataException>(() => _registration.Register(Host, bad, entry));
        void RejectHello(ServiceHello bad) => Reject(frame with { Payload = GameWire.WritePayload(bad) });

        Assert.Throws<InvalidDataException>(() => _registration.Register(Population, frame, entry));
        var management = Wire(frame with { Kind = "host.lookup", Source = Controller, Sequence = null, OperationId = Guid.NewGuid() });
        Assert.Throws<InvalidDataException>(() => _registration.Register(Controller, management, entry));
        Reject(frame with { Target = Agent with { Id = "other" } });
        Reject(frame with { Source = Host with { Scope = Scope with { World = "asia" } } });
        Reject(frame with { AssignmentRevision = Revision - 1 });
        Reject(frame with { Generation = entry.Generation + 1 });
        Reject(frame with { Generation = null });
        Reject(frame with { CorrelationId = Guid.NewGuid() });
        Reject(frame with { Sequence = null });
        Reject(frame with { Sequence = 0 });
        Reject(frame with { Step = 1 });
        Reject(frame with { OperationId = Guid.NewGuid() });
        Reject(frame with { Deadline = _time.GetUtcNow() });
        Reject(frame with { Deadline = _time.GetUtcNow().AddMinutes(1).AddTicks(1) });
        Reject(frame with { Payload = GameWire.WritePayload(new { hello.Identity, hello.Offered }) });
        RejectHello(hello with { Identity = Host with { Id = "other" } });
        RejectHello(hello with { Identity = Host with { Role = PeerRole.Population } });
        RejectHello(hello with { Identity = Host with { Scope = Scope with { Environment = "live" } } });
        RejectHello(hello with { ProcessId = Guid.NewGuid() });
        RejectHello(hello with { Generation = entry.Generation - 1 });
        Assert.Throws<InvalidDataException>(() => _registration.Report(1, true, [entry with { Hello = hello }], []));
    }

    [Theory]
    [InlineData(PeerRole.GameHost, Capability.None)]
    [InlineData(PeerRole.GameHost, Capability.Restart)]
    [InlineData(PeerRole.GameHost, Capability.Simulation | Capability.Population)]
    [InlineData(PeerRole.GameHost, (Capability)9)]
    [InlineData(PeerRole.Population, Capability.Simulation)]
    [InlineData(PeerRole.Population, Capability.Population | Capability.Restart)]
    public void UnknownAndCrossRoleCapabilitiesAreRejected(PeerRole role, Capability offered)
    {
        var service = role == PeerRole.GameHost ? Host : Population;
        var entry = Inventory(service);
        var frame = Hello(service, entry, offered);
        Assert.Throws<InvalidDataException>(() => _registration.Register(service, frame, entry));
    }

    [Fact]
    public void OnlyCurrentManagedRunningInventoryCanBackAHello()
    {
        var entry = Inventory(Host);
        var frame = Hello(Host, entry);
        void Reject(ServiceObservation bad) =>
            Assert.Throws<InvalidDataException>(() => _registration.Register(Host, frame, bad));
        Reject(entry with { Managed = false });
        Reject(entry with { Running = false });
        Reject(entry with { ServiceId = "host-b" });
        Reject(entry with { ProcessId = Guid.NewGuid() });
        Reject(entry with { Generation = entry.Generation + 1 });
        Reject(entry with { ContainerId = "abc" });
        Reject(entry with { ContainerId = new string('G', 64) });
        Reject(entry with { Digest = "" });
        Reject(entry with { Digest = new string('z', 64) });
        var empty = entry with { ProcessId = Guid.Empty };
        Assert.Throws<InvalidDataException>(() => _registration.Register(Host, Hello(Host, empty), empty));
    }

    [Fact]
    public void RestartInvalidatesAllPreviousProofsEvenIfTheServiceIdIsReused()
    {
        var first = Inventory(Host);
        var original = Hello(Host, first, sequence: 71);
        var prior = _registration.Register(Host, original, first);
        Assert.Equal(DirectoryUpdate.Accepted, Apply(_registration.Report(1, true, [prior], [])));
        var next = Inventory(Host, 'b');
        Assert.Throws<InvalidDataException>(() => _registration.Register(Host, Hello(Host, next), next));
        Assert.Throws<InvalidDataException>(() => _registration.Report(2, false, [prior with { ContainerId = next.ContainerId }], []));
        next = next with { Generation = first.Generation + 1 };
        var current = _registration.Register(Host, Hello(Host, next), next);
        Assert.Throws<InvalidDataException>(() => _registration.Register(Host, original, first));
        Assert.Throws<InvalidDataException>(() => _registration.Report(2, false, [prior], []));
        Assert.Equal(DirectoryUpdate.Accepted, Apply(_registration.Report(2, false, [current], [])));
        Assert.Equal(next.ProcessId, Assert.Single(_directory.Discover(Capability.Simulation)).ProcessId);
    }

    [Fact]
    public void AgentReconnectNeedsFreshProofAndMissingDeltaRequiresSnapshot()
    {
        var entry = Inventory(Host);
        var first = _registration.Register(Host, Hello(Host, entry), entry);
        var old = _registration.Report(1, true, [first], []);
        var session = _directory.Open(Agent, _session.NodeId, _session.BootId);
        var registration = new GameHostRegistration(session, Controller, Revision, _time);
        Assert.Equal(DirectoryUpdate.Stale, _directory.Apply(session, Wire(old)));
        Assert.Throws<InvalidDataException>(() => registration.Report(1, true, [first], []));
        Assert.Throws<InvalidDataException>(() => registration.Register(Host, Hello(Host, entry), entry));
        var fresh = registration.Register(Host, Hello(Host, entry, session: session), entry);
        DirectoryUpdate Send(long sequence, bool snapshot) =>
            _directory.Apply(session, Wire(registration.Report(sequence, snapshot, [fresh], [])));
        Assert.Equal(DirectoryUpdate.Accepted, Send(1, true));
        Assert.Equal(DirectoryUpdate.SnapshotRequired, Send(3, false));
        Assert.Empty(_directory.Discover(Capability.Simulation));
        Assert.Equal(DirectoryUpdate.Accepted, Send(3, true));
        Assert.Equal(session, Assert.Single(_directory.Discover(Capability.Simulation)).Link);
    }

    [Fact]
    public void RetryingTheSameMessageDoesNotRenewItsTenSecondLifetime()
    {
        var entry = Inventory(Host);
        var hello = Hello(Host, entry);
        var registered = _registration.Register(Host, hello, entry);
        _time.Advance(9);
        Assert.Same(registered, _registration.Register(Host, Wire(hello), entry));
        var last = _registration.Report(1, true, [registered], []);
        Assert.Equal(_time.GetUtcNow().AddSeconds(1), last.Deadline);
        Assert.Equal(DirectoryUpdate.Accepted, Apply(last));
        Assert.Single(_directory.Discover(Capability.Simulation));
        _time.Advance(1);
        Assert.Empty(_directory.Discover(Capability.Simulation));
        Assert.Throws<InvalidDataException>(() => Apply(last));
        Assert.Throws<InvalidDataException>(() => _registration.Report(2, false, [registered], []));
        Assert.Throws<InvalidDataException>(() => _registration.Register(Host, hello, entry));
        var renewed = _registration.Register(Host, Hello(Host, entry, sequence: 2), entry);
        Assert.Throws<InvalidDataException>(() => _registration.Report(2, false, [registered], []));
        Assert.Equal(DirectoryUpdate.Accepted, Apply(_registration.Report(2, true, [renewed], [])));
        Assert.Single(_directory.Discover(Capability.Simulation));
    }

    [Theory]
    [InlineData("removed")]
    [InlineData("omitted")]
    [InlineData("stopped")]
    public void OldHelloCannotRestoreWithdrawnRestartCapabilityEvenAfterRemovalOrExpiry(string withdrawal)
    {
        var entry = Inventory(Host);
        var a = Hello(Host, entry, Capability.Simulation | Capability.Restart, sequence: 41);
        var b = Hello(Host, entry, Capability.Simulation, sequence: 42);
        var prior = _registration.Register(Host, a, entry);
        var current = _registration.Register(Host, b, entry);
        Assert.Throws<InvalidDataException>(() => _registration.Register(Host, Wire(a), entry));
        Assert.Throws<InvalidDataException>(() => _registration.Register(Host, a with { Sequence = 42 }, entry));
        Assert.Throws<InvalidDataException>(() => _registration.Report(1, true, [prior], []));
        Assert.Equal(DirectoryUpdate.Accepted, Apply(_registration.Report(1, true, [current], [])));
        var withoutService = withdrawal switch
        {
            "removed" => _registration.Report(2, false, [], [Host.Id]),
            "omitted" => _registration.Report(2, true, [], []),
            "stopped" => _registration.Report(2, false, [entry with { Running = false }], []),
            _ => throw new ArgumentOutOfRangeException(nameof(withdrawal))
        };
        Assert.Equal(DirectoryUpdate.Accepted, Apply(withoutService));
        Assert.Throws<InvalidDataException>(() => _registration.Register(Host, a, entry));
        Assert.Throws<InvalidDataException>(() => _registration.Register(Host, b, entry));
        Assert.Throws<InvalidDataException>(() => _registration.Report(3, false, [current], []));
        _time.Advance(10);
        Assert.Throws<InvalidDataException>(() => _registration.Register(Host, a, entry));
        Assert.Throws<InvalidDataException>(() => _registration.Register(Host, b with { MessageId = Guid.NewGuid() }, entry));
        var next = _registration.Register(Host, Hello(Host, entry, sequence: 43), entry);
        Assert.Equal(Capability.Simulation, next.Hello!.Offered);
    }

    [Fact]
    public void SessionBoundsReplayHistoryWithoutEvictingTheSequenceOfAnExpiredIdentity()
    {
        ServiceObservation Register(int index)
        {
            var service = Host with { Id = $"host-{index}" };
            var entry = Inventory(service) with { ContainerId = index.ToString("x64") };
            return _registration.Register(service, Hello(service, entry), entry);
        }
        var entries = Enumerable.Range(1, GameDirectory.MaxServices).Select(Register).ToArray();
        Assert.Equal(DirectoryUpdate.Accepted, Apply(_registration.Report(1, true, entries, [])));
        Assert.Throws<InvalidDataException>(() => Register(entries.Length + 1));
        Assert.Throws<InvalidDataException>(() => _registration.Report(2, false, [.. entries, entries[0]], []));
        _time.Advance(10);
        Assert.Throws<InvalidDataException>(() => Register(entries.Length + 1));
        var first = Host with { Id = entries[0].ServiceId };
        Assert.Throws<InvalidDataException>(() => _registration.Register(first, Hello(first, entries[0]), entries[0]));
        var current = _registration.Register(first, Hello(first, entries[0], sequence: 2), entries[0]);
        _registration.Report(2, true, [current], []);
    }

    [Fact]
    public void InvalidSessionAndReportIdentityNeverProduceAFrame()
    {
        void Reject(AgentSession session, PeerIdentity controller, long revision = Revision) =>
            Assert.Throws<InvalidDataException>(() => new GameHostRegistration(session, controller, revision, _time));
        Reject(_session with { SessionId = Guid.Empty }, Controller);
        Reject(_session with { BootId = Guid.Empty }, Controller);
        Reject(_session with { Agent = Host }, Controller);
        Reject(_session with { NodeId = "" }, Controller);
        Reject(_session, Controller with { Scope = Scope with { World = "asia" } });
        Reject(_session, Agent);
        Reject(_session, Controller, 0);
        Assert.Throws<InvalidDataException>(() => _registration.Report(0, true, [], []));
        Assert.Throws<InvalidDataException>(() => _registration.Report(1, true, [], [Host.Id]));
        Assert.Throws<InvalidDataException>(() => _registration.Report(1, false, [], [""]));
        Assert.Throws<InvalidDataException>(() => _registration.Report(1, false, [null!], []));
    }
}
