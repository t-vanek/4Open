using FourOpen.Agent.Worker;
using FourOpen.Communication;
using FourOpen.Communication.GameHost;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed class GameHostControlTests : IDisposable
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock _clock = new();
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory();
    private readonly Guid _node = Guid.NewGuid(), _operation = Guid.NewGuid();
    private static readonly GameScope Scope = new("lab", "europe");
    private static readonly PeerIdentity Controller = new(Scope, PeerRole.Orchestrator, "control");
    private readonly AgentSession _session = new("node-a", new(Scope, PeerRole.Agent, "agent-a"),
        Guid.NewGuid(), Guid.NewGuid());
    private readonly PatchJournal _journal;
    private readonly HostRestart _order;
    private int _calls;

    public GameHostControlTests()
    {
        _journal = new PatchJournal(_dir.FullName, Scope.Environment, _node, _clock);
        var route = new ServiceRoute(_session, 7, new(Scope, PeerRole.GameHost, "east"),
            new string('a', 64), new string('A', 64), 3, Guid.NewGuid(), Capability.Simulation | Capability.Restart);
        _order = new HostRestart(Guid.NewGuid(), Guid.NewGuid(), new string('B', 64), route, _clock.Now.AddSeconds(30));
    }

    public void Dispose() => _dir.Delete(true);
    private PatchJournal Reopen() => new(_dir.FullName, Scope.Environment, _node, _clock, createIfMissing: false);

    private GameHostControl Control(AgentSession? session = null, Func<HostRestart, bool>? allowed = null,
        Func<string, ServiceRoute?>? observe = null, Func<HostRestart, CancellationToken, Task<bool>>? restart = null,
        PatchJournal? journal = null, PeerIdentity? controller = null) =>
        new(journal ?? _journal, controller ?? Controller, session ?? _session, allowed ?? (_ => true),
            observe ?? (_ => _order.Target), restart ?? ((_, _) => { _calls++; return Task.FromResult(true); }), _clock);

    private GameEnvelope Request(bool lookup = false, HostRestart? command = null) =>
        new(2, lookup ? "host.lookup" : "host.restart", 1, Controller, _session.Agent, Guid.NewGuid(),
            Guid.NewGuid(), _clock.Now.AddSeconds(15), 7, GameWire.WritePayload(command ?? _order), _operation, Generation: 3);

    private async Task<HostOutcome> Send(GameHostControl agent, GameEnvelope request, CancellationToken token = default,
        bool? recorded = null)
    {
        var reply = await agent.HandleAsync(request.Source, GameWire.Decode(GameWire.Encode(request)), token);
        GameWire.Validate(reply, request.Target, request.Source, _clock.Now);
        Assert.Equal(("host.result", request.CorrelationId, request.OperationId, request.AssignmentRevision,
            request.Generation, _clock.Now.AddSeconds(15)), (reply.Kind, reply.CorrelationId, reply.OperationId,
            reply.AssignmentRevision, reply.Generation, reply.Deadline));
        var result = GameWire.ReadPayload<HostResult>(reply);
        if (recorded is { } expected) Assert.Equal(expected, result.Recorded);
        Assert.Equal(request.OperationId, result.OperationId);
        Assert.Equal(Names.Hash(GameWire.ReadPayload<HostRestart>(request)), result.Fingerprint);
        return result.Outcome;
    }

    [Fact]
    public async Task ReconnectResolvesTheOriginalResultDespiteAnExpiredApprovalAndAReplacedProcess()
    {
        var original = Control();
        Assert.Equal(HostOutcome.Unknown, await Send(original, Request(lookup: true), recorded: false));
        Assert.Equal(HostOutcome.Succeeded, await Send(original, Request(), recorded: true));
        _clock.Now = _clock.Now.AddMinutes(2);
        var fresh = _session with { SessionId = Guid.NewGuid(), BootId = Guid.NewGuid() };
        int observations = 0;
        var replacement = Control(fresh, journal: Reopen(), observe: _ =>
        {
            observations++;
            return _order.Target with { Link = fresh, ProcessId = Guid.NewGuid() };
        });
        Assert.Equal(HostOutcome.Succeeded, await Send(replacement, Request(lookup: true), recorded: true));
        Assert.Equal(HostOutcome.Succeeded, await Send(replacement, Request()));
        var different = _order with { OperatorId = Guid.NewGuid() };
        Assert.Equal(HostOutcome.Conflict, await Send(replacement, Request(true, different), recorded: false));
        Assert.Equal(0, observations);
        Assert.Equal(1, _calls);
    }

    [Fact]
    public async Task TheSamePlanCanAddressTwoHostsButCannotRestartOneTwice()
    {
        var first = Control();
        Assert.Equal(HostOutcome.Succeeded, await Send(first, Request()));
        Assert.Equal(HostOutcome.Conflict, await Send(first, Request() with { OperationId = Guid.NewGuid() }));
        var other = _order.Target with { Service = _order.Target.Service with { Id = "west" },
            ContainerId = new string('c', 64), ProcessId = Guid.NewGuid() };
        var request = Request(command: _order with { Target = other }) with { OperationId = Guid.NewGuid() };
        Assert.Equal(HostOutcome.Succeeded, await Send(Control(observe: _ => other), request));
        var next = _order.Target with { ProcessId = Guid.NewGuid(), Generation = 4 };
        var later = Request(command: _order with { PlanId = Guid.NewGuid(), Target = next })
            with { OperationId = Guid.NewGuid(), Generation = next.Generation };
        Assert.Equal(HostOutcome.Succeeded, await Send(Control(observe: _ => next), later, recorded: true));
        Assert.Equal(3, _calls);
    }

    [Fact]
    public async Task LookupRequiresTheSameApprovedOperatorControllerAgentAndPhysicalJournal()
    {
        Assert.Equal(HostOutcome.Succeeded, await Send(Control(), Request()));
        var lookup = Request(lookup: true);
        Assert.Equal(HostOutcome.Denied, await Send(Control(allowed: _ => false), lookup, recorded: false));
        var otherController = Controller with { Id = "another" };
        Assert.Equal(HostOutcome.Denied, await Send(Control(controller: otherController), lookup with { Source = otherController }));
        var otherAgent = _session with { Agent = _session.Agent with { Id = "agent-b" } };
        Assert.Equal(HostOutcome.Denied, await Send(Control(otherAgent), lookup with { Target = otherAgent.Agent }));
        var changed = _order with { Target = _order.Target with { Link = otherAgent } };
        Assert.Equal(HostOutcome.Denied, await Send(Control(otherAgent), Request(true, changed) with { Target = otherAgent.Agent }));
        File.Move(Path.Combine(_dir.FullName, "steps.db"), Path.Combine(_dir.FullName, "missing.db"));
        Assert.Equal(HostOutcome.Unavailable, await Send(Control(), lookup, recorded: false));
        Assert.Equal(HostOutcome.Unavailable, await Send(Control(), Request()));
        Assert.Equal(1, _calls);
    }

    [Fact]
    public async Task ForgedAndStaleRequestsCannotReachTheAdapter()
    {
        int checks = 0;
        var control = Control(allowed: _ => { checks++; return true; });
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            control.HandleAsync(Controller with { Id = "other" }, Request()));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            control.HandleAsync(Controller, Request() with { Deadline = _clock.Now }));
        Assert.Equal(0, checks);
        Assert.Equal(HostOutcome.Conflict, await Send(control, Request() with { Generation = 4 }));
        Assert.Equal(HostOutcome.Conflict, await Send(control, Request() with { AssignmentRevision = 8 }));
        Assert.Equal(HostOutcome.Conflict, await Send(Control(_session with { SessionId = Guid.NewGuid() }), Request()));
        Assert.Equal(HostOutcome.Denied, await Send(control, Request(command: _order with { ExpiresAt = _clock.Now })));
        Assert.Equal(HostOutcome.Denied, await Send(control, Request(command: _order with { Approval = "invalid" })));
        Assert.Equal(HostOutcome.Unknown, await Send(control, Request(lookup: true)));
        Assert.Equal(0, _calls);
    }

    [Theory]
    [InlineData("container", HostOutcome.Conflict)]
    [InlineData("digest", HostOutcome.Conflict)]
    [InlineData("boot", HostOutcome.Conflict)]
    [InlineData("process", HostOutcome.Conflict)]
    [InlineData("capability", HostOutcome.Conflict)]
    [InlineData("missing", HostOutcome.Unavailable)]
    [InlineData("revoked", HostOutcome.Denied)]
    [InlineData("expired", HostOutcome.Denied)]
    public async Task RechecksTheWholeRouteAndPolicyAfterReservation(string change, HostOutcome expected)
    {
        int reads = 0, checks = 0;
        var target = _order.Target;
        var agent = Control(allowed: _ => ++checks == 1 || change != "revoked", observe: _ =>
        {
            if (++reads == 1) return target;
            if (change == "expired") _clock.Now = _clock.Now.AddSeconds(16);
            return change switch
            {
                "container" => target with { ContainerId = new string('b', 64) },
                "digest" => target with { Digest = new string('C', 64) },
                "boot" => target with { Link = _session with { BootId = Guid.NewGuid() } },
                "process" => target with { ProcessId = Guid.NewGuid() },
                "capability" => target with { Capabilities = Capability.Simulation },
                "missing" => null,
                _ => target
            };
        });
        Assert.Equal(expected, await Send(agent, Request(), recorded: true));
        Assert.Equal(expected, await Send(Control(journal: Reopen()), Request(lookup: true), recorded: true));
        Assert.Equal(0, _calls);
    }

    [Fact]
    public async Task RevocationDuringFinalObservationStopsTheRestart()
    {
        int observations = 0;
        bool authorized = true;
        var agent = Control(allowed: _ => authorized, observe: _ =>
        {
            if (++observations == 2) authorized = false;
            return _order.Target;
        });
        Assert.Equal(HostOutcome.Denied, await Send(agent, Request(), recorded: true));
        Assert.Equal(2, observations);
        Assert.Equal(HostOutcome.Denied, await Send(Control(journal: Reopen()), Request(lookup: true), recorded: true));
        Assert.Equal(0, _calls);
    }

    [Fact]
    public async Task AnUnresponsiveAdapterCannotReplayAfterTheEnvelopeDeadline()
    {
        var late = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = Control(restart: (_, _) => { _calls++; return late.Task; });
        try
        {
            var request = Request() with { Deadline = _clock.Now.AddMilliseconds(120) };
            Assert.Equal(HostOutcome.Unknown, await Send(agent, request).WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { late.SetResult(true); }
        Assert.Equal(HostOutcome.Unknown, await Send(Control(journal: Reopen()), Request()));
        Assert.Equal(1, _calls);
    }

    [Fact]
    public async Task InFlightReservationIsVisibleAndCancellationCannotAuthorizeASecondAttempt()
    {
        using var cancel = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = Control(restart: (_, _) => { _calls++; entered.SetResult(); return pending.Task; });
        var running = Send(agent, Request(), cancel.Token, recorded: false);
        var competing = Request(command: _order with { PlanId = Guid.NewGuid() }) with { OperationId = Guid.NewGuid() };
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HostOutcome.Unknown, await Send(Control(journal: Reopen()), Request(), recorded: false));
            Assert.Equal(HostOutcome.Conflict, await Send(Control(journal: Reopen()), competing, recorded: false));
            cancel.Cancel();
            Assert.Equal(HostOutcome.Unknown, await running.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { pending.SetResult(true); }
        Assert.Equal(HostOutcome.Unknown, await Send(Control(journal: Reopen()), Request(lookup: true), recorded: false));
        Assert.Equal(HostOutcome.Conflict, await Send(Control(journal: Reopen()), competing, recorded: false));
        Assert.Equal(HostOutcome.Unknown, await Send(Control(journal: Reopen()), Request()));
        Assert.Equal(1, _calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnconfirmedAdapterResultIsDurable(bool throws)
    {
        var agent = Control(restart: (_, _) =>
        {
            _calls++;
            if (throws) throw new IOException("lost controller reply");
            return Task.FromResult(false);
        });
        Assert.Equal(HostOutcome.Unknown, await Send(agent, Request()));
        Assert.Equal(HostOutcome.Unknown, await Send(Control(journal: Reopen()), Request()));
        Assert.Equal(1, _calls);
    }
}
