using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FourOpen.Communication.GameHost;

namespace FourOpen.Communication.Tests;

public sealed class GameWireTests
{
    private const string Sample = "population.region-sample";
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly GameScope Scope = new("lab", "europe");
    private static readonly PeerIdentity Host = new(Scope, PeerRole.GameHost, "host-a");
    private static readonly PeerIdentity Population = new(Scope, PeerRole.Population, "population");
    private static readonly PeerIdentity Orchestrator = new(Scope, PeerRole.Orchestrator, "orchestrator");
    private static readonly PeerIdentity Agent = new(Scope, PeerRole.Agent, "agent-a");
    private sealed record CountPayload(int Count);

    private static GameEnvelope Frame(string kind = Sample)
    {
        var (source, target) = kind switch
        {
            Sample => (Host, Population),
            "population.accepted" => (Population, Host),
            "host.restart" or "host.lookup" or "directory.open" => (Orchestrator, Agent),
            "directory.boot" => (Agent, Orchestrator),
            "service.probe" => (Agent, Host),
            "service.hello" => (Host, Agent),
            "host.result" or "directory.snapshot" or "directory.delta" => (Agent, Orchestrator),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var frame = new GameEnvelope(2, kind, 1, source, target, Guid.NewGuid(), Guid.NewGuid(),
            Now.AddSeconds(15), 1, JsonSerializer.SerializeToElement(new { Count = 3 }));
        return kind switch
        {
            Sample or "population.accepted" => frame with { Sequence = 1, Step = 1, Generation = 1 },
            "directory.boot" or "directory.open" => frame,
            "service.probe" => frame with { Generation = 1 },
            "service.hello" => frame with { Sequence = 1, Generation = 1 },
            "directory.snapshot" or "directory.delta" => frame with { Sequence = 1 },
            _ => frame with { OperationId = Guid.NewGuid(), Generation = 1 }
        };
    }

    [Theory]
    [InlineData(Sample)]
    [InlineData("population.accepted")]
    [InlineData("host.restart")]
    [InlineData("host.lookup")]
    [InlineData("host.result")]
    [InlineData("directory.snapshot")]
    [InlineData("directory.delta")]
    [InlineData("directory.boot")]
    [InlineData("directory.open")]
    [InlineData("service.probe")]
    [InlineData("service.hello")]
    public void EachKindRoundTripsOnlyOnItsAuthorizedRoute(string kind)
    {
        var original = Frame(kind);
        byte[] bytes = GameWire.Encode(original);
        var decoded = GameWire.Decode(bytes);
        GameWire.Validate(decoded, original.Source, original.Target, Now);
        Assert.Equal(original with { Payload = decoded.Payload }, decoded);
        Assert.True(JsonElement.DeepEquals(original.Payload, decoded.Payload));
        Assert.Equal(3, GameWire.ReadPayload<CountPayload>(decoded).Count);

        foreach (var sender in Enum.GetValues<PeerRole>())
        foreach (var receiver in Enum.GetValues<PeerRole>())
        {
            if (sender == original.Source.Role && receiver == original.Target.Role) continue;
            if (kind == "service.hello" && sender == PeerRole.Population && receiver == PeerRole.Agent ||
                kind == "service.probe" && receiver == PeerRole.Population && sender == PeerRole.Agent)
            {
                var allowed = original with
                {
                    Source = original.Source with { Role = sender },
                    Target = original.Target with { Role = receiver }
                };
                GameWire.Validate(GameWire.Decode(GameWire.Encode(allowed)), allowed.Source, allowed.Target, Now);
                continue;
            }
            Reject(original with
            {
                Source = original.Source with { Role = sender },
                Target = original.Target with { Role = receiver }
            });
        }
    }

    [Theory]
    [InlineData("service.hello")]
    [InlineData("service.probe")]
    [InlineData("directory.boot")]
    [InlineData("directory.open")]
    public void RegistrationCannotCarryAControlOperationOrUseTheWrongSequence(string kind)
    {
        var frame = Frame(kind);
        Reject(frame with { OperationId = Guid.NewGuid() });
        Reject(frame with { Step = 1 });
        Reject(frame with { Sequence = frame.Sequence == null ? 1 : null });
        Reject(frame with { Generation = frame.Generation == null ? 1 : null });
    }

    [Theory]
    [InlineData("host.restart")]
    [InlineData("host.lookup")]
    [InlineData("host.result")]
    public void ManagementRequiresAnOperationAndGenerationWithoutSimulationCounters(string kind)
    {
        var command = Frame(kind);
        Reject(command with { OperationId = null });
        Reject(command with { OperationId = Guid.Empty });
        Reject(command with { Generation = null });
        Reject(command with { Generation = 0 });
        Reject(command with { Step = 1 });
        Reject(command with { Sequence = 1 });
    }

    [Theory]
    [InlineData("directory.snapshot")]
    [InlineData("directory.delta")]
    public void DirectoryMessagesHaveTheirOwnSequenceAndNoOperationOrSimulationFields(string kind)
    {
        var directory = Frame(kind);
        Reject(directory with { Sequence = null });
        Reject(directory with { Sequence = 0 });
        Reject(directory with { OperationId = Guid.NewGuid() });
        Reject(directory with { Generation = 1 });
        Reject(directory with { Step = 1 });
    }

    [Fact]
    public void SampleRequiresPositiveCountersAndCannotCarryAnOperation()
    {
        var sample = Frame();
        Reject(sample with { Generation = null });
        Reject(sample with { Generation = 0 });
        Reject(sample with { Sequence = null });
        Reject(sample with { Sequence = -1 });
        Reject(sample with { Step = null });
        Reject(sample with { Step = 0 });
        Reject(sample with { OperationId = Guid.NewGuid() });
    }

    [Fact]
    public void BothEncodingAndDispatchRejectIncompleteOrUnsupportedHeaders()
    {
        var sample = Frame();
        Reject(sample with { Version = 1 });
        Reject(sample with { Version = 3 });
        Reject(sample with { PayloadVersion = 2 });
        Reject(sample with { Kind = "population.unknown" });
        Reject(sample with { MessageId = Guid.Empty });
        Reject(sample with { CorrelationId = Guid.Empty });
        Reject(sample with { AssignmentRevision = 0 });
        Reject(sample with { Deadline = default });
        Reject(sample with { Payload = default });
        Reject(sample with { Payload = JsonSerializer.SerializeToElement(3) });
        Reject(sample with { Source = Host with { Role = (PeerRole)999 } });
        Reject(sample with { Source = Host with { Id = "host-a\n" } });
        Reject(sample with { Target = Population with { Id = new string('a', 41) } });
        var invalid = Scope with { World = "" };
        Reject(sample with { Source = Host with { Scope = invalid }, Target = Population with { Scope = invalid } });
    }

    private static void Reject(GameEnvelope frame)
    {
        Assert.Throws<InvalidDataException>(() => GameWire.Encode(frame));
        Assert.Throws<InvalidDataException>(() => GameWire.Validate(frame, frame.Source, frame.Target, Now));
    }

    [Theory]
    [InlineData("live", "europe")]
    [InlineData("lab", "asia")]
    public void SourceTargetAndAuthenticatedChannelMustShareTheExactScope(string environment, string world)
    {
        var sample = Frame();
        var other = new GameScope(environment, world);
        var foreignHost = Host with { Scope = other };
        var foreignPopulation = Population with { Scope = other };
        Reject(sample with { Source = foreignHost });
        Reject(sample with { Target = foreignPopulation });
        Assert.Throws<InvalidDataException>(() => GameWire.Validate(sample, foreignHost, Population, Now));
        Assert.Throws<InvalidDataException>(() => GameWire.Validate(sample, Host, foreignPopulation, Now));

        var validElsewhere = GameWire.Decode(GameWire.Encode(sample with { Source = foreignHost, Target = foreignPopulation }));
        GameWire.Validate(validElsewhere, foreignHost, foreignPopulation, Now);
        Assert.Throws<InvalidDataException>(() => GameWire.Validate(validElsewhere, Host, Population, Now));
    }

    [Fact]
    public void DispatchChecksBothAuthenticatedIdsAndRolesEvenForAValidManagementFrame()
    {
        var frame = GameWire.Decode(GameWire.Encode(Frame("host.restart")));
        Assert.Throws<InvalidDataException>(() => GameWire.Validate(frame, Orchestrator with { Id = "other" }, Agent, Now));
        Assert.Throws<InvalidDataException>(() => GameWire.Validate(frame, Orchestrator, Agent with { Id = "agent-b" }, Now));
        Assert.Throws<InvalidDataException>(() => GameWire.Validate(frame, Orchestrator with { Role = PeerRole.GameHost }, Agent, Now));
        Assert.Throws<InvalidDataException>(() => GameWire.Validate(frame, Orchestrator, Agent with { Role = PeerRole.GameHost }, Now));
    }

    [Fact]
    public void AFrameCanExpireBetweenReceptionAndDispatchAndMayNeverExtendPastOneMinute()
    {
        var frame = GameWire.Decode(GameWire.Encode(Frame() with { Deadline = Now.AddMinutes(1) }));
        GameWire.Validate(frame, Host, Population, Now);
        GameWire.Validate(frame, Host, Population, frame.Deadline.AddTicks(-1));
        Assert.Throws<InvalidDataException>(() => GameWire.Validate(frame, Host, Population, frame.Deadline));
        Assert.Throws<InvalidDataException>(() => GameWire.Validate(frame, Host, Population, frame.Deadline.AddTicks(1)));
        Assert.Throws<InvalidDataException>(() => GameWire.Validate(frame, Host, Population, Now.AddTicks(-1)));
    }

    [Fact]
    public void TheByteLimitIncludesTheEnvelopeAndEvenTrailingWhitespace()
    {
        Assert.Equal(65_536, GameWire.MaxFrameBytes);
        var frame = Frame();
        GameEnvelope Padded(int count) => frame with { Payload = JsonSerializer.SerializeToElement(new { Pad = new string('a', count) }) };
        int room = GameWire.MaxFrameBytes - GameWire.Encode(Padded(0)).Length;
        var full = GameWire.Encode(Padded(room));
        Assert.Equal(GameWire.MaxFrameBytes, full.Length);
        Assert.Equal(room, GameWire.Decode(full).Payload.GetProperty("Pad").GetString()!.Length);
        Assert.Throws<InvalidDataException>(() => GameWire.Encode(Padded(room + 1)));
        byte[] tooLong = [.. full, (byte)' '];
        Assert.Throws<InvalidDataException>(() => GameWire.Decode(tooLong));
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{")]
    public void EmptyTruncatedOrNonEnvelopeJsonIsRejected(string json) =>
        Assert.Throws<InvalidDataException>(() => GameWire.Decode(Encoding.UTF8.GetBytes(json)));

    [Theory]
    [InlineData("Version", "1")]
    [InlineData("Version", "3")]
    [InlineData("PayloadVersion", "0")]
    [InlineData("Kind", "\"HOST.RESTART\"")]
    [InlineData("AssignmentRevision", "9223372036854775808")]
    [InlineData("Deadline", "\"tomorrow\"")]
    [InlineData("MessageId", "null")]
    [InlineData("Payload", "[]")]
    [InlineData("Target", "null")]
    [InlineData("Source.Role", "0")]
    [InlineData("Source.Role", "\"0\"")]
    [InlineData("Source.Role", "\"Admin\"")]
    [InlineData("Source.Role", "\"orchestrator\"")]
    [InlineData("Source.Role", "\"Orchestrator \"")]
    [InlineData("Source.Role", "\"Orchestrator, Orchestrator\"")]
    [InlineData("Target.Role", "\"Agent, Orchestrator\"")]
    [InlineData("Source.Role", null)] // Missing would otherwise deserialize as Orchestrator (enum zero).
    [InlineData("Source.Scope", "null")]
    [InlineData("Source.Id", "null")]
    [InlineData("Target.Bypass", "true")]
    [InlineData("Unchecked", "true")]
    public void RawManagementFramesCannotBypassStructuralChecks(string field, string? json)
    {
        var node = JsonNode.Parse(GameWire.Encode(Frame("host.restart")))!.AsObject();
        var path = field.Split('.');
        var owner = path.Length == 1 ? node : node[path[0]]!.AsObject();
        if (json == null) Assert.True(owner.Remove(path[^1]));
        else owner[path[^1]] = JsonNode.Parse(json);
        byte[] wire = JsonSerializer.SerializeToUtf8Bytes(node);
        Assert.Throws<InvalidDataException>(() => GameWire.Decode(wire));
    }

    [Theory]
    [InlineData("\"Version\":", "\"Version\":1,\"Version\":")]
    [InlineData("\"Id\":", "\"\\u0049d\":\"other\",\"Id\":")]
    [InlineData("\"Count\":", "\"Count\":1,\"Count\":")]
    [InlineData("\"Count\":", "\"Data\":[{\"X\":0,\"X\":1}],\"Count\":")]
    public void DuplicateMembersAreRejectedAtEveryDepthIncludingEscapedNames(string marker, string replacement)
    {
        var original = Encoding.UTF8.GetString(GameWire.Encode(Frame()));
        var altered = original.Replace(marker, replacement, StringComparison.Ordinal);
        Assert.NotEqual(original, altered);
        Assert.Throws<InvalidDataException>(() => GameWire.Decode(Encoding.UTF8.GetBytes(altered)));
    }

    [Fact]
    public void DecodeRejectsMalformedUtf8TrailingDocumentsAndExcessiveDepth()
    {
        var bytes = GameWire.Encode(Frame());
        byte[] extra = [.. bytes, (byte)'{', (byte)'}'];
        Assert.Throws<InvalidDataException>(() => GameWire.Decode(extra));
        var nested = JsonNode.Parse(bytes)!.AsObject();
        nested["Payload"] = JsonNode.Parse("{\"Data\":" + new string('[', 17) + "0" + new string(']', 17) + "}");
        Assert.Throws<InvalidDataException>(() => GameWire.Decode(JsonSerializer.SerializeToUtf8Bytes(nested)));
        bytes[bytes.AsSpan().IndexOf("host-a"u8)] = 0xff;
        Assert.Throws<InvalidDataException>(() => GameWire.Decode(bytes));
    }

    [Fact]
    public void OpaquePayloadStringsStillRequireValidUtf8()
    {
        var frame = Frame() with { Payload = JsonSerializer.SerializeToElement(new { Label = "inside-payload" }) };
        var bytes = GameWire.Encode(frame);
        bytes[bytes.AsSpan().IndexOf("inside-payload"u8)] = 0xff;
        Assert.Throws<InvalidDataException>(() => GameWire.Decode(bytes));
    }

    [Fact]
    public void LocallyProvidedPayloadCannotEmitDuplicateMembers()
    {
        var frame = Frame() with { Payload = JsonElement.Parse("{\"Count\":3,\"Count\":4}") };
        Assert.Throws<InvalidDataException>(() => GameWire.Encode(frame));
    }

    [Fact]
    public void DirectoryPayloadUsesTheSameCanonicalRoleEncodingAsTheEnvelope()
    {
        var hello = new ServiceHello(Host, Guid.NewGuid(), 1, Capability.Simulation);
        var service = new ServiceObservation(Host.Id, "container-a", "sha256:" + new string('a', 64),
            1, hello.ProcessId, true, true, hello);
        var report = new DirectoryReport(Guid.NewGuid(), Guid.NewGuid(), [service], []);
        var frame = Frame("directory.snapshot") with { Payload = GameWire.WritePayload(report) };
        var decoded = GameWire.Decode(GameWire.Encode(frame));
        var identity = decoded.Payload.GetProperty("Observations")[0].GetProperty("Hello").GetProperty("Identity");
        Assert.Equal("GameHost", identity.GetProperty("Role").GetString());
        var recovered = GameWire.ReadPayload<DirectoryReport>(decoded);
        Assert.Equal(service, Assert.Single(recovered.Observations));

        var forged = decoded.Payload.GetRawText().Replace("\"GameHost\"", "\"GameHost, Orchestrator\"", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() =>
            GameWire.ReadPayload<DirectoryReport>(decoded with { Payload = JsonElement.Parse(forged) }));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"Count\":\"3\"}")]
    [InlineData("{\"Count\":null}")]
    [InlineData("{\"Count\":3,\"Hidden\":true}")]
    public void TypedPayloadRejectsMissingUnknownOrMistypedFields(string json)
    {
        var frame = Frame() with { Payload = JsonElement.Parse(json) };
        var decoded = GameWire.Decode(GameWire.Encode(frame));
        Assert.Throws<InvalidDataException>(() => GameWire.ReadPayload<CountPayload>(decoded));
    }
}
