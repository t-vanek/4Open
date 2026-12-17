using System.Text.Json;
using FourOpen.Communication.GameHost;

namespace FourOpen.Communication.Tests;

public sealed class PopulationQueryTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(1);
    private static readonly GameScope Scope = new("lab", "europe");
    private static readonly PeerIdentity Control = new(Scope, PeerRole.Orchestrator, "orchestrator");
    private static readonly PeerIdentity Agent = new(Scope, PeerRole.Agent, "agent-a");
    private static readonly PeerIdentity Service = new(Scope, PeerRole.Population, "population");
    private static readonly AgentSession Link = new("node-a", Agent, Guid.NewGuid(), Guid.NewGuid());
    private static readonly ServiceRoute Route = new(Link, 7, Service, new string('b', 64), new string('C', 64),
        3, Guid.NewGuid(), Capability.Population);
    private static readonly PopulationQuery Query = new(Route, 2);
    private static readonly PopulationView Zero = new("lab", "europe", 2, "Complete", 0, 1, 1, 0);

    private static GameEnvelope Request(bool downstream) => Query.Request(downstream ? Agent : Control,
        downstream ? Service : Agent, Guid.NewGuid(), Now.AddSeconds(15));

    private static GameEnvelope Cross(GameEnvelope frame, PeerIdentity from, PeerIdentity to)
    {
        var wire = GameWire.Decode(GameWire.Encode(frame));
        GameWire.Validate(wire, from, to, Now);
        return wire;
    }

    [Theory]
    [InlineData("Unknown", null, null, null, null)]
    [InlineData("Empty", null, 0, 0, null)]
    [InlineData("Empty", null, 0, 3, null)]
    [InlineData("Partial", 0L, 1, 2, 0L)]
    [InlineData("Partial", 11L, 2, 3, 823L)]
    [InlineData("Complete", 0L, 2, 2, 0L)]
    [InlineData("Complete", 4294967296L, 3, 3, 120L)]
    public void TwoHopsPreserveCoverageAndDifferentiateZeroFromMissingData(
        string status, long? players, int? covered, int? expected, long? age)
    {
        var view = new PopulationView("lab", "europe", 2, status, players, covered, expected, age);
        if (status == "Unknown") Assert.Equal(PopulationView.Unknown(Scope, 2), view);
        var incoming = Cross(Request(false), Control, Agent);
        var agentQuery = PopulationQuery.Read(incoming, Route);
        var outgoing = Cross(agentQuery.Request(Agent, Service, incoming.CorrelationId, incoming.Deadline),
            Agent, Service);
        var local = PopulationQuery.Read(outgoing, Route);
        Assert.Equal(Query, local);
        var answer = Cross(local.Respond(outgoing, view), Service, Agent);
        var relayed = Cross(agentQuery.Respond(incoming, agentQuery.Receive(outgoing, answer, Now)), Agent, Control);
        Assert.Equal(view, Query.Receive(incoming, relayed, Now));

        GameEnvelope[] frames = [incoming, outgoing, answer, relayed];
        Assert.Distinct(frames.Select(frame => frame.MessageId));
        Assert.All(frames, frame =>
        {
            Assert.Equal(incoming.CorrelationId, frame.CorrelationId);
            Assert.Equal(incoming.Deadline, frame.Deadline);
            Assert.Equal(Route.AssignmentRevision, frame.AssignmentRevision);
            Assert.Equal(Route.Generation, frame.Generation);
            Assert.Null(frame.OperationId);
            Assert.Null(frame.Sequence);
            Assert.Null(frame.Step);
        });
        Assert.Equal("population.query", outgoing.Kind);
        Assert.Equal("population.result", relayed.Kind);
    }

    private static void RejectFrame(GameEnvelope frame)
    {
        Assert.Throws<InvalidDataException>(() => GameWire.Encode(frame));
        // Simulate an incoming frame without relying on the local encoder's checks.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(GameWire.WritePayload(frame));
        Assert.Throws<InvalidDataException>(() => GameWire.Decode(bytes));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WirePermitsExactlyTwoReadOnlyRoutesPerDirection(bool downstream)
    {
        var request = Request(downstream);
        foreach (var frame in new[] { request, Query.Respond(request, Zero) })
        {
            foreach (var sender in Enum.GetValues<PeerRole>())
            foreach (var receiver in Enum.GetValues<PeerRole>())
            {
                var route = frame.Kind == "population.query" ? (sender, receiver) : (receiver, sender);
                if (route is (PeerRole.Orchestrator, PeerRole.Agent) or (PeerRole.Agent, PeerRole.Population))
                    continue;
                RejectFrame(frame with
                {
                    Source = frame.Source with { Role = sender },
                    Target = frame.Target with { Role = receiver }
                });
            }
            RejectFrame(frame with { OperationId = Guid.NewGuid() });
            RejectFrame(frame with { Step = 1 });
            RejectFrame(frame with { Sequence = 1 });
            RejectFrame(frame with { Generation = null });
            RejectFrame(frame with { Generation = 0 });
            RejectFrame(frame with { AssignmentRevision = 0 });
            RejectFrame(frame with { Target = frame.Target with { Scope = Scope with { World = "asia" } } });
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AuthenticatedPeersMustAlsoBelongToTheRequestedRoute(bool downstream, bool otherService)
    {
        var from = downstream ? Agent : Control;
        var to = downstream ? Service : Agent;
        if (otherService) to = Service with { Id = "population-b" };
        else if (downstream) from = Agent with { Id = "agent-b" };
        else to = Agent with { Id = "agent-b" };
        var request = Request(downstream);
        var frame = Cross(request with { Source = from, Target = to }, from, to);
        var response = Cross(Query.Respond(request, Zero) with { Source = to, Target = from }, to, from);
        Assert.Throws<InvalidDataException>(() => PopulationQuery.Read(frame, Route));
        Assert.Throws<InvalidDataException>(() => Query.Respond(frame, Zero));
        Assert.Throws<InvalidDataException>(() => Query.Receive(frame, response, Now));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DelayedOrMismatchedRepliesDoNotSatisfyANewRequest(bool downstream)
    {
        var request = Request(downstream);
        var response = Query.Respond(request, Zero);
        void Reject(GameEnvelope answer) =>
            Assert.Throws<InvalidDataException>(() => Query.Receive(request, answer, Now));

        Assert.Equal(Zero, Query.Receive(request, response, request.Deadline.AddTicks(-1)));
        Assert.Throws<InvalidDataException>(() => Query.Receive(request, response, request.Deadline));
        Assert.Throws<InvalidDataException>(() => Query.Receive(Request(downstream), response, Now));
        Reject(response with { Deadline = Now });
        Reject(response with { Deadline = request.Deadline.AddTicks(1) });
        Reject(response with { MessageId = request.MessageId });
        Reject(response with { CorrelationId = Guid.NewGuid() });
        Reject(response with { AssignmentRevision = Route.AssignmentRevision - 1 });
        Reject(response with { Generation = Route.Generation - 1 });
        Reject(response with { Source = response.Source with { Id = "other" } });
        Reject(response with { Target = response.Target with { Id = "other" } });
        Reject(downstream
            ? response with { Kind = "service.hello", Sequence = 1 }
            : response with { Kind = "host.result", OperationId = Guid.NewGuid() });

        var otherChannel = request with { Payload = GameWire.WritePayload(Query with { Channel = 3 }) };
        Assert.Throws<InvalidDataException>(() => Query.Receive(otherChannel, response, Now));
        Assert.Throws<InvalidDataException>(() => Query.Respond(otherChannel, Zero));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheCurrentProcessAndSessionMustMatchInBothPayloads(bool downstream)
    {
        var request = Request(downstream);
        var response = Query.Respond(request, Zero);
        var changed = new[]
        {
            Route with { Link = Link with { BootId = Guid.NewGuid() } },
            Route with { Link = Link with { SessionId = Guid.NewGuid() } },
            Route with { Link = Link with { NodeId = "node-b" } },
            Route with { ProcessId = Guid.NewGuid() },
            Route with { Service = Service with { Id = "other" } },
            Route with { ContainerId = new string('d', 64) },
            Route with { Digest = new string('E', 64) },
            Route with { Generation = Route.Generation - 1 },
            Route with { AssignmentRevision = Route.AssignmentRevision - 1 },
            Route with { Capabilities = Capability.Population | Capability.Restart }
        };
        foreach (var old in changed)
        {
            var stale = request with { Payload = GameWire.WritePayload(Query with { Target = old }) };
            Assert.Throws<InvalidDataException>(() => PopulationQuery.Read(stale, Route));
            var answer = response with { Payload = GameWire.WritePayload(new { Target = old, View = Zero }) };
            Assert.Throws<InvalidDataException>(() => Query.Receive(request, answer, Now));
        }
    }

    [Fact]
    public void TheServiceRejectsConflictingHeadersAndInvalidLocalAssignments()
    {
        var request = Request(true);
        void Reject(GameEnvelope frame) => Assert.Throws<InvalidDataException>(() => PopulationQuery.Read(frame, Route));
        Reject(request with { Kind = "service.probe" });
        Reject(request with { Generation = Route.Generation + 1 });
        Reject(request with { AssignmentRevision = Route.AssignmentRevision - 1 });
        Reject(request with { Payload = GameWire.WritePayload(new { Target = Route }) });
        var channelZero = Query with { Channel = 0 };
        var zero = request with { Payload = GameWire.WritePayload(channelZero) };
        Assert.Equal(channelZero, PopulationQuery.Read(zero, Route));
        var view = Zero with { Channel = 0 };
        Assert.Equal(view, channelZero.Receive(zero, channelZero.Respond(zero, view), Now));
        Reject(request with { Payload = GameWire.WritePayload(new { Target = Route, Query.Channel, IncludeNames = true }) });
        var invalid = Route with { Capabilities = Capability.Restart };
        var invalidRequest = request with { Payload = GameWire.WritePayload(Query with { Target = invalid }) };
        Assert.Throws<InvalidDataException>(() => PopulationQuery.Read(invalidRequest, invalid));
    }

    [Theory]
    [InlineData("Unknown", 0L, null, null, null)]
    [InlineData("Unknown", null, 0, 0, null)]
    [InlineData("Unknown", null, null, null, 0L)]
    [InlineData("Empty", 0L, 0, 1, null)]
    [InlineData("Empty", null, 1, 2, null)]
    [InlineData("Empty", null, 0, -1, null)]
    [InlineData("Empty", null, 0, null, null)]
    [InlineData("Empty", null, 0, 0, 0L)]
    [InlineData("Partial", 1L, 0, 1, 0L)]
    [InlineData("Partial", 1L, 1, 1, 0L)]
    [InlineData("Partial", 1L, 2, 1, 0L)]
    [InlineData("Partial", 1L, 1, 2, -1L)]
    [InlineData("Complete", null, 1, 1, 0L)]
    [InlineData("Complete", -1L, 1, 1, 0L)]
    [InlineData("Complete", 0L, 0, 0, 0L)]
    [InlineData("Complete", 1L, 1, 2, 0L)]
    [InlineData("Complete", 1L, 1, 1, null)]
    [InlineData("Other", 0L, 1, 1, 0L)]
    public void InconsistentCoverageIsRejectedBeforeSendingAndOnReceipt(
        string status, long? players, int? covered, int? expected, long? age) =>
        RejectView(new PopulationView("lab", "europe", 2, status, players, covered, expected, age));

    [Fact]
    public void AResultForAnotherChannelOrWorldCannotBecomeTheDisplayedCount()
    {
        RejectView(Zero with { Channel = 3 });
        RejectView(Zero with { Environment = "prod" });
        RejectView(Zero with { World = "asia" });
        RejectView(PopulationView.Unknown(Scope, 0));
    }

    private static void RejectView(PopulationView view)
    {
        var request = Request(false);
        Assert.Throws<InvalidDataException>(() => Query.Respond(request, view));
        var answer = Query.Respond(request, Zero) with
        {
            Payload = GameWire.WritePayload(new { Target = Route, View = view })
        };
        Assert.Throws<InvalidDataException>(() => Query.Receive(request, answer, Now));
    }
}
