using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using FourOpen.Agent.Worker;
using FourOpen.Communication;
using FourOpen.Communication.GameHost;
using FourOpen.Game.Runtime;
using FourOpen.Orchestrator.Host.Infrastructure;
using Microsoft.Data.Sqlite;
using static FourOpen.Communication.Tests.GamePeerCertificates;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed class GameHostRestartTests : IAsyncLifetime
{
    private static readonly GameScope Scope = new("lab", "europe");
    private static readonly PeerIdentity Controller = new(Scope, PeerRole.Orchestrator, "control");
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("fop4-");
    private readonly Guid _operator = Guid.NewGuid();
    private readonly string _yaml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Europe.v2.example.yaml"));
    private readonly GameDirectory _directory;
    private readonly Dictionary<PeerIdentity, IGameAgent> _connections = [];
    private readonly LocalAgent[] _nodes;
    private InstalledWorld? _world;

    public GameHostRestartTests()
    {
        _world = new(Scope, 0, Names.Hash(_yaml), "runtime-lab-2", "game-database", Names.Hash("policy"),
            [new("node-a", 2, 2, 16 << 20), new("node-b", 2, 2, 16 << 20)]);
        ServiceGrant Grant(char id) => new($"host-{id}", $"node-{id}", PeerRole.GameHost,
            Names.Hash(id), Capability.Simulation | Capability.Restart);
        _directory = new(Controller, 7, [new("node-a", "agent-a"), new("node-b", "agent-b")], [Grant('b'), Grant('a')]);
        _nodes = [new(this, 'a'), new(this, 'b')];
    }

    private GameHostRestarts Planner(Func<PeerIdentity, IGameAgent?>? connect = null) =>
        new(_root.FullName, _directory, id => id == _operator ? _world : null,
            connect ?? (peer => _connections.GetValueOrDefault(peer)), TimeProvider.System);

    // Independent journals and runtime instances, with a loopback adapter for the cases
    // that inject failures between dispatch and acknowledgement.
    private sealed class LocalAgent : IGameAgent
    {
        private readonly GameHostRestartTests _lab;
        private readonly char _id;
        private readonly Guid _machine = Guid.NewGuid();
        private RegionRuntime _runtime = new(automaticTimers: false);
        private RegionLoop _loop;
        private long _generation = 1, _sequence;
        private Guid _process = Guid.NewGuid();
        private GameHostRegistration _registration = null!;
        internal GameHostControl Control = null!;
        internal bool LoseReply;
        internal Func<bool> Allowed = () => true;
        internal Action? OnRestart;
        internal int Restarts;
        internal readonly List<string> Calls = [];
        public AgentSession Link { get; private set; } = null!;

        internal LocalAgent(GameHostRestartTests lab, char id)
        {
            _lab = lab;
            _id = id;
            _loop = Start();
            Connect();
        }

        private RegionLoop Start() => _runtime.AddRegion(new(new(1, 0), $"host-{_id}", _generation));

        internal void Connect()
        {
            var name = $"node-{_id}";
            Link = _lab._directory.Open(new(Scope, PeerRole.Agent, $"agent-{_id}"), name, Guid.NewGuid());
            _registration = new(Link, Controller, 7, TimeProvider.System);
            _sequence = 0;
            Report();
            var journal = new PatchJournal(Path.Combine(_lab._root.FullName, name), "lab", _machine, TimeProvider.System);
            Control = new(journal, Controller, Link, order => order.OperatorId == _lab._operator && Allowed(),
                service => service == $"host-{_id}" ? new ServiceRoute(Link, 7,
                    new(Scope, PeerRole.GameHost, service), new string(_id, 64), Names.Hash(_id), _generation,
                    _process, Capability.Restart | Capability.Simulation) : null,
                async (order, token) =>
                {
                    Assert.Equal(_process, order.Target.ProcessId);
                    await ReplaceAsync();
                    Restarts++;
                    OnRestart?.Invoke();
                    return true;
                }, TimeProvider.System);
            _lab._connections[Link.Agent] = this;
        }

        private void Report()
        {
            var peer = new PeerIdentity(Scope, PeerRole.GameHost, $"host-{_id}");
            var hello = new ServiceHello(peer, _process, _generation, Capability.Restart | Capability.Simulation);
            var frame = new GameEnvelope(2, "service.hello", 1, peer, Link.Agent, Guid.NewGuid(), Link.SessionId,
                DateTimeOffset.UtcNow.AddSeconds(10), 7, GameWire.WritePayload(hello), Sequence: 1, Generation: _generation);
            var observed = new ServiceObservation(peer.Id, new string(_id, 64), Names.Hash(_id), _generation,
                _process, true, true, null);
            var entry = _registration.Register(peer, Wire(frame), observed);
            var report = _registration.Report(++_sequence, true, [entry], []);
            Assert.Equal(DirectoryUpdate.Accepted, _lab._directory.Apply(Link, Wire(report)));
        }

        private static GameEnvelope Wire(GameEnvelope frame) => GameWire.Decode(GameWire.Encode(frame));

        internal async Task ReplaceAsync(bool report = true)
        {
            await _runtime.DisposeAsync();
            _runtime = new(automaticTimers: false);
            _generation++;
            _process = Guid.NewGuid();
            _loop = Start();
            if (report) Report();
        }

        internal async Task<long> TickAsync()
        {
            var done = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.Equal(Admission.Accepted, await _loop.PostAsync(turn =>
            {
                done.SetResult(turn.Step);
                return ValueTask.CompletedTask;
            }));
            return await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        public async Task<GameEnvelope> ExchangeAsync(GameEnvelope frame, CancellationToken token)
        {
            Calls.Add(frame.Kind);
            var response = await Control.HandleAsync(Controller, Wire(frame), token);
            if (LoseReply) throw new IOException("Reply lost.");
            return Wire(response);
        }

        internal ValueTask StopAsync() => _runtime.DisposeAsync();
    }

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync()
    {
        foreach (var node in _nodes) await node.StopAsync();
        _root.Delete(recursive: true);
    }

    [Fact]
    public async Task ApprovedGroupReachesBothAgentsOnceInStableOrder()
    {
        var planner = Planner();
        var plan = planner.Preview(_operator, _yaml);
        Assert.Equal(["host-a", "host-b"], plan.Targets.Select(t => t.Route.Service.Id));
        var result = await planner.ConfirmAsync(_operator, plan.PlanId, plan.Approval);
        Assert.All(result, status => Assert.Equal(HostOutcome.Succeeded, status.Outcome));
        Assert.All(_nodes, node => Assert.Equal(1, node.Restarts));
        Assert.Equal(result, await Planner().VerifyAsync(_operator, plan.PlanId));
        await Assert.ThrowsAsync<InvalidDataException>(() => planner.ConfirmAsync(_operator, plan.PlanId, plan.Approval));
        Assert.All(_nodes, node => Assert.Equal(["host.restart"], node.Calls));
    }

    [Theory]
    [InlineData("host-a", 0)]
    [InlineData("host-b", 1)]
    public async Task PreviewHostApprovalAndReceiptApplyOnlyToTheSelectedService(string service, int selected)
    {
        var planner = Planner();
        var group = planner.Preview(_operator, _yaml);
        var plan = planner.PreviewHost(_operator, _yaml, service);
        var target = Assert.Single(plan.Targets);
        Assert.Equal(group.Targets[selected].Route, target.Route);
        Assert.NotEqual(Guid.Empty, target.OperationId);
        Assert.NotEqual(group.Approval, plan.Approval);
        Assert.NotEqual(plan.Approval, (plan with { InventoryHash = null }).Approval);
        await Assert.ThrowsAsync<InvalidDataException>(() => planner.ConfirmAsync(_operator, group.PlanId, plan.Approval));
        await Assert.ThrowsAsync<InvalidDataException>(() => planner.ConfirmAsync(_operator, plan.PlanId, group.Approval));
        Assert.All(_nodes, node => Assert.Empty(node.Calls));

        var result = Assert.Single(await Planner().ConfirmAsync(_operator, plan.PlanId, plan.Approval));
        Assert.Equal(new RestartStatus(service, target.OperationId, HostOutcome.Succeeded), result);
        Assert.Equal(result, Assert.Single(await Planner().VerifyAsync(_operator, plan.PlanId)));
        var history = Assert.Single(Planner().History(_operator, plan.PlanId));
        Assert.Equal("Closed", history.Phase);
        Assert.Equal(target, Assert.Single(history.Plan.Targets));
        Assert.Equal(result, Assert.Single(history.Steps));
        Assert.Equal(["host.restart"], _nodes[selected].Calls);
        Assert.Equal(1, _nodes[selected].Restarts);
        Assert.Empty(_nodes[1 - selected].Calls);
        Assert.Equal(0, _nodes[1 - selected].Restarts);
    }

    [Fact]
    public void PreviewHostNeverFallsBackToAGroupWhenTheSelectorOrWorldIsInvalid()
    {
        var planner = Planner();
        foreach (var service in new[] { null, "", " ", "host-a ", "HOST-A", "host-a,host-b", "*", "node-b",
                     "host-c", "population" })
            Assert.Throws<InvalidDataException>(() => planner.PreviewHost(_operator, _yaml, service!));
        Assert.Throws<UnauthorizedAccessException>(() => planner.PreviewHost(Guid.NewGuid(), _yaml, "host-b"));
        Assert.Throws<InvalidDataException>(() => planner.PreviewHost(_operator, _yaml + "\n# changed", "host-b"));
        _directory.Close(_nodes[0].Link);
        Assert.Throws<InvalidDataException>(() => planner.PreviewHost(_operator, _yaml, "host-b"));
        Assert.Empty(planner.History(_operator));
        Assert.All(_nodes, node => Assert.Empty(node.Calls));
    }

    [Theory]
    [InlineData("target-process")]
    [InlineData("other-process")]
    [InlineData("other-session")]
    [InlineData("other-offline")]
    public async Task PreviewHostRequiresTheEntireInventoryToMatchBeforeConfirmation(string change)
    {
        var plan = Planner().PreviewHost(_operator, _yaml, "host-b");
        switch (change)
        {
            case "target-process": await _nodes[1].ReplaceAsync(); break;
            case "other-process": await _nodes[0].ReplaceAsync(); break;
            case "other-session": _nodes[0].Connect(); break;
            case "other-offline": _directory.Close(_nodes[0].Link); break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => Planner().ConfirmAsync(_operator, plan.PlanId, plan.Approval));
        Assert.All(_nodes, node => Assert.Empty(node.Calls));
        Assert.Equal("Preview", Assert.Single(Planner().History(_operator, plan.PlanId)).Phase);
    }

    [Fact]
    public async Task PreviewHostRechecksTheUnselectedProcessAfterTheFinalPermissionCheck()
    {
        var plan = Planner().PreviewHost(_operator, _yaml, "host-b");
        await Assert.ThrowsAsync<InvalidDataException>(() => Planner().ConfirmAsync(_operator, plan.PlanId,
            plan.Approval, stillAllowed: async () => { await _nodes[0].ReplaceAsync(); return true; }));
        Assert.All(_nodes, node => Assert.Empty(node.Calls));
        var step = Assert.Single(await Planner().VerifyAsync(_operator, plan.PlanId));
        Assert.Equal("host-b", step.Service);
        Assert.Equal(HostOutcome.Conflict, step.Outcome);
    }

    [Fact]
    public async Task PreviewHostLostAckOnlyLooksUpTheSelectedOperationAfterBothProcessesChange()
    {
        var plan = Planner().PreviewHost(_operator, _yaml, "host-b");
        _nodes[1].LoseReply = true;
        var issued = Assert.Single(await Planner().ConfirmAsync(_operator, plan.PlanId, plan.Approval));
        Assert.Equal(HostOutcome.Unknown, issued.Outcome);
        _nodes[1].LoseReply = false;
        _nodes[1].Connect();
        await _nodes[0].ReplaceAsync();
        var receipt = Assert.Single(await Planner().VerifyAsync(_operator, plan.PlanId));
        Assert.Equal(issued with { Outcome = HostOutcome.Succeeded }, receipt);
        Assert.Equal(["host.restart", "host.lookup"], _nodes[1].Calls);
        Assert.Equal(1, _nodes[1].Restarts);
        Assert.Empty(_nodes[0].Calls);
    }

    [Theory]
    [InlineData("process")]
    [InlineData("session")]
    [InlineData("scope-policy")]
    [InlineData("hash")]
    public async Task AChangedGroupRequiresANewPreviewBeforeAnyExecution(string change)
    {
        var planner = Planner();
        var plan = planner.Preview(_operator, _yaml);
        if (change == "process") await _nodes[1].ReplaceAsync();
        if (change == "session") _nodes[1].Connect();
        if (change == "scope-policy") _world = _world! with { PolicyHash = Names.Hash("changed") };
        var approval = change == "hash" ? Names.Hash("no") : plan.Approval;
        await Assert.ThrowsAsync<InvalidDataException>(() => planner.ConfirmAsync(_operator, plan.PlanId, approval));
        Assert.All(_nodes, node => Assert.Empty(node.Calls));
    }

    [Fact]
    public async Task PolicyIsCheckedWhenObtainingAConnectionAndBetweenTargets()
    {
        var original = _world;
        var planner = Planner(peer => { _world = null; return _connections[peer]; });
        var plan = planner.Preview(_operator, _yaml);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => planner.ConfirmAsync(_operator, plan.PlanId, plan.Approval));
        Assert.All(_nodes, n => Assert.Empty(n.Calls));
        _world = original;
        planner = Planner();
        plan = planner.Preview(_operator, _yaml);
        _nodes[0].OnRestart = () => _world = null;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => planner.ConfirmAsync(_operator, plan.PlanId, plan.Approval));
        Assert.Equal(1, _nodes[0].Restarts);
        Assert.Empty(_nodes[1].Calls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task SessionChangedByPolicyAfterReservationStopsTheEntireGroupBeforeDispatch(int node)
    {
        var plan = Planner().Preview(_operator, _yaml);
        var previous = _nodes[node].Link;
        AgentSession? replacement = null;
        // Trigger only once the first reservation is visible from a separate connection.
        // Keep the old transport alive so checking its cached Link cannot detect the change.
        using var journal = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_root.FullName, "game-host-v2.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        journal.Open();
        using var pending = journal.CreateCommand();
        pending.CommandText = "SELECT EXISTS(SELECT 1 FROM Attempts WHERE Operation=$id AND Finished IS NULL)";
        pending.Parameters.AddWithValue("$id", plan.Targets[0].OperationId);
        InstalledWorld? Policy(Guid actor)
        {
            if (actor != _operator) return null;
            if (replacement == null && (long)pending.ExecuteScalar()! == 1)
                replacement = _directory.Open(previous.Agent, previous.NodeId, previous.BootId);
            return _world;
        }

        var planner = new GameHostRestarts(_root.FullName, _directory, Policy, peer => _connections[peer], TimeProvider.System);
        await Assert.ThrowsAsync<InvalidDataException>(() => planner.ConfirmAsync(_operator, plan.PlanId, plan.Approval));
        Assert.NotNull(replacement);
        Assert.NotEqual(previous.SessionId, replacement.SessionId);
        Assert.All(_nodes, n => Assert.Empty(n.Calls));
        var status = await Planner().VerifyAsync(_operator, plan.PlanId);
        Assert.Equal(HostOutcome.Conflict, status[0].Outcome);
        Assert.Null(status[1].Outcome);
    }

    [Fact]
    public async Task CancellationDuringLastPermissionCheckLeavesNoAmbiguousReceipt()
    {
        var planner = Planner();
        var plan = planner.Preview(_operator, _yaml);
        using var stop = new CancellationTokenSource();
        Task<bool> CancelBeforeDispatch()
        {
            stop.Cancel();
            return Task.FromResult(true);
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            planner.ConfirmAsync(_operator, plan.PlanId, plan.Approval, stop.Token, CancelBeforeDispatch));
        Assert.All(_nodes, node => Assert.Empty(node.Calls));
        var history = Planner().History(_operator, plan.PlanId).Single();
        Assert.Equal("Closed", history.Phase);
        Assert.Equal(HostOutcome.Unavailable, history.Steps[0].Outcome);
        Assert.Null(history.Steps[1].Outcome);

        var next = planner.Preview(_operator, _yaml);
        Assert.All(await planner.ConfirmAsync(_operator, next.PlanId, next.Approval),
            status => Assert.Equal(HostOutcome.Succeeded, status.Outcome));
        Assert.All(_nodes, node => Assert.Equal(["host.restart"], node.Calls));
    }

    [Fact]
    public async Task FailedAccountCheckAfterFirstSuccessStopsAndRecordsTheSecondReservation()
    {
        var planner = Planner();
        var plan = planner.Preview(_operator, _yaml);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            planner.ConfirmAsync(_operator, plan.PlanId, plan.Approval,
                stillAllowed: () => Task.FromResult(_nodes[0].Restarts == 0)));
        var view = Planner().History(_operator, plan.PlanId).Single();
        Assert.Equal("Closed", view.Phase);
        Assert.Equal(HostOutcome.Succeeded, view.Steps[0].Outcome);
        Assert.Equal(HostOutcome.Denied, view.Steps[1].Outcome);
        Assert.Single(_nodes[0].Calls);
        Assert.Empty(_nodes[1].Calls);
    }

    [Fact]
    public void RejectsUnapprovedWorldOrUnderprovisionedNode()
    {
        var planner = Planner();
        Assert.Throws<UnauthorizedAccessException>(() => planner.Preview(Guid.NewGuid(), _yaml));
        Assert.Throws<InvalidDataException>(() => planner.Preview(_operator, _yaml.Replace("europe", "other")));
        _world = _world! with { Revision = 1 };
        Assert.Throws<InvalidDataException>(() => planner.Preview(_operator, _yaml));
        _world = _world with { Revision = 0, Budgets = [new("node-a", 2, 2, (16 << 20) - 1)] };
        Assert.Throws<InvalidDataException>(() => planner.Preview(_operator, _yaml));
    }

    [Fact]
    public async Task UndisclosedLocalReplacementConflictsBeforeTheAdapterCanRestartAnything()
    {
        var planner = Planner();
        var plan = planner.Preview(_operator, _yaml);
        await _nodes[0].ReplaceAsync(report: false);
        var statuses = await planner.ConfirmAsync(_operator, plan.PlanId, plan.Approval);
        Assert.Equal(HostOutcome.Conflict, statuses[0].Outcome);
        Assert.Null(statuses[1].Outcome);
        Assert.All(_nodes, node => Assert.Equal(0, node.Restarts));
    }

    [Fact]
    public async Task NoAgentMeansNoControlButTheSimulationKeepsRunning()
    {
        var planner = Planner();
        var plan = planner.Preview(_operator, _yaml);
        Assert.Equal(1, await _nodes[0].TickAsync());
        _connections.Remove(_nodes[0].Link.Agent);
        var status = await planner.ConfirmAsync(_operator, plan.PlanId, plan.Approval);
        Assert.Equal(HostOutcome.Unavailable, status[0].Outcome);
        Assert.Null(status[1].Outcome);
        Assert.All(_nodes, node => Assert.Empty(node.Calls));
        Assert.Equal(2, await _nodes[0].TickAsync());
    }

    [Fact]
    public async Task LostAckSurvivesReopeningBothJournalsAndOnlyTriggersLookup()
    {
        var planner = Planner();
        var plan = planner.Preview(_operator, _yaml);
        _nodes[0].LoseReply = true;
        var first = await planner.ConfirmAsync(_operator, plan.PlanId, plan.Approval);
        Assert.Equal(HostOutcome.Unknown, first[0].Outcome);
        Assert.Null(first[1].Outcome);
        _nodes[0].LoseReply = false;
        _nodes[0].Connect();
        var reopened = Planner();
        var another = reopened.Preview(_operator, _yaml);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reopened.ConfirmAsync(_operator, another.PlanId, another.Approval));
        var final = await reopened.VerifyAsync(_operator, plan.PlanId);
        Assert.Equal(HostOutcome.Succeeded, final[0].Outcome);
        Assert.Null(final[1].Outcome);
        Assert.Equal(["host.restart", "host.lookup"], _nodes[0].Calls);
        Assert.Empty(_nodes[1].Calls);
        Assert.Equal(1, _nodes[0].Restarts);
    }

    private async Task<RestartPlan> LoseRestartAckAsync()
    {
        var planner = Planner();
        var plan = planner.Preview(_operator, _yaml);
        _nodes[0].LoseReply = true;
        var status = await planner.ConfirmAsync(_operator, plan.PlanId, plan.Approval);
        _nodes[0].LoseReply = false;
        Assert.Equal(HostOutcome.Unknown, status[0].Outcome);
        Assert.Null(status[1].Outcome);
        Assert.Equal(1, _nodes[0].Restarts);
        return plan;
    }

    [Fact]
    public async Task RevocationWhileConnectingForVerificationPreventsLookup()
    {
        var plan = await LoseRestartAckAsync();
        var world = _world;
        var planner = Planner(peer =>
        {
            _world = null;
            return _connections[peer];
        });
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => planner.VerifyAsync(_operator, plan.PlanId));
        Assert.Null(_world);
        Assert.Equal(["host.restart"], _nodes[0].Calls);
        Assert.Empty(_nodes[1].Calls);

        _world = world;
        var resolved = await Planner().VerifyAsync(_operator, plan.PlanId);
        Assert.Equal(HostOutcome.Succeeded, resolved[0].Outcome);
        Assert.Equal(["host.restart", "host.lookup"], _nodes[0].Calls);
    }

    [Fact]
    public async Task RevocationDuringLookupWithholdsTheRecordedResultFromTheOperator()
    {
        var plan = await LoseRestartAckAsync();
        var world = _world;
        var agent = _nodes[0];
        // The Agent still authorizes the lookup and returns a durable success. Only
        // the controller's permission to disclose that answer has been revoked.
        agent.Allowed = () => { _world = null; return true; };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Planner().VerifyAsync(_operator, plan.PlanId));
        Assert.Null(_world);
        Assert.Equal(["host.restart", "host.lookup"], agent.Calls);
        Assert.Empty(_nodes[1].Calls);

        agent.Allowed = () => true;
        _world = world;
        var resolved = await Planner().VerifyAsync(_operator, plan.PlanId);
        Assert.Equal(HostOutcome.Succeeded, resolved[0].Outcome);
        Assert.Null(resolved[1].Outcome);
        Assert.Equal(1, agent.Restarts);
    }

    [Fact]
    public async Task LostDenialIsFinalOnlyAfterReadingTheOriginalDurableResult()
    {
        var planner = Planner();
        var plan = planner.Preview(_operator, _yaml);
        int checks = 0;
        var agent = _nodes[0];
        agent.Allowed = () => ++checks == 1; // revoked after reservation, before the adapter
        agent.LoseReply = true;
        var pending = await planner.ConfirmAsync(_operator, plan.PlanId, plan.Approval);
        Assert.Equal(HostOutcome.Unknown, pending[0].Outcome);
        agent.LoseReply = false;
        var blocked = await Planner().VerifyAsync(_operator, plan.PlanId);
        Assert.Equal(HostOutcome.Unknown, blocked[0].Outcome); // a new denial says nothing about the old step
        agent.Allowed = () => true;
        var resolved = await Planner().VerifyAsync(_operator, plan.PlanId);
        Assert.Equal(HostOutcome.Denied, resolved[0].Outcome);
        Assert.Null(resolved[1].Outcome);
        Assert.All(_nodes, node => Assert.Equal(0, node.Restarts));
        var next = planner.Preview(_operator, _yaml);
        Assert.All(await planner.ConfirmAsync(_operator, next.PlanId, next.Approval),
            entry => Assert.Equal(HostOutcome.Succeeded, entry.Outcome));
    }

    [Fact]
    public async Task RealTlsControlLinkExecutesOnlyAtTheAgent()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = limit.Token;
        using var root = RootCertificate();
        using var server = Issue(root, "control.test", true);
        using var client = Issue(root, "agent.test", false);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var outbound = new TcpClient(AddressFamily.InterNetwork);
        var accept = listener.AcceptTcpClientAsync(token);
        await outbound.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
        using var inbound = await accept;
        var node = _nodes[0];
        var open = PeerChannel.AcceptAsync(inbound.GetStream(),
            new(Controller, server, root, node.Link.Agent, client.GetCertHashString(HashAlgorithmName.SHA256)), token);
        await using var agent = await PeerChannel.ConnectAsync(outbound.GetStream(), "control.test",
            new(node.Link.Agent, client, root, Controller, server.GetCertHashString(HashAlgorithmName.SHA256)), token);
        await using var control = await open;
        _connections[node.Link.Agent] = new GameAgentConnection(node.Link, control);
        var planner = Planner();
        var plan = planner.Preview(_operator, _yaml);
        var confirm = planner.ConfirmAsync(_operator, plan.PlanId, plan.Approval, token);
        var request = await agent.ReadAsync(token);
        Assert.Equal("host.restart", request.Kind);
        var result = await node.Control.HandleAsync(agent.AuthenticatedPeer, request, token);
        await agent.WriteAsync(result, token);
        Assert.All(await confirm, entry => Assert.Equal(HostOutcome.Succeeded, entry.Outcome));
        Assert.All(_nodes, n => Assert.Equal(1, n.Restarts));
    }
}
