using System.Text.Json;
using System.Text.Json.Serialization;

namespace FourOpen.Communication.GameHost;

// This protocol is independent of both the 4OPN monitor and the deployment hub's
// Handshake.Version. The transport binds a certificate to one identity in one world.
public sealed record GameScope(string Environment, string World);
public enum PeerRole { Orchestrator, Agent, GameHost, Population }
public sealed record PeerIdentity(GameScope Scope, PeerRole Role, string Id);

public sealed record GameEnvelope(int Version, string Kind, int PayloadVersion, PeerIdentity Source,
    PeerIdentity Target, Guid MessageId, Guid CorrelationId, DateTimeOffset Deadline, long AssignmentRevision,
    JsonElement Payload, Guid? OperationId = null, long? Sequence = null, long? Step = null, long? Generation = null);

public sealed record HostRestart(Guid PlanId, Guid OperatorId, string Approval, ServiceRoute Target,
    DateTimeOffset ExpiresAt);
public enum HostOutcome { Unknown, Succeeded, Denied, Conflict, Unavailable }
public sealed record HostResult(Guid OperationId, string Fingerprint, HostOutcome Outcome, bool Recorded = false);

public static class GameWire
{
    public const int MaxFrameBytes = 64 * 1024;
    public const int Version = 2;

    // Enum.TryParse and the framework converter also accept comma-joined names, even on
    // non-flag enums. A peer has exactly one role and a single canonical spelling.
    private sealed class RoleConverter : JsonConverter<PeerRole>
    {
        public override PeerRole Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String && reader.GetString() is { } name &&
                Enum.TryParse<PeerRole>(name, out var role) && Enum.GetName(role) == name) return role;
            throw new JsonException("Invalid peer role.");
        }

        public override void Write(Utf8JsonWriter writer, PeerRole value, JsonSerializerOptions options) =>
            writer.WriteStringValue(Enum.GetName(value) ?? throw new JsonException("Invalid peer role."));
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        AllowDuplicateProperties = false,
        MaxDepth = 16,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        Converters = { new RoleConverter() }
    };

    public static bool Valid(PeerIdentity? peer) => peer is { Scope: { } scope } &&
        Names.Valid(scope.Environment) && Names.Valid(scope.World) && Names.Valid(peer.Id) && Enum.IsDefined(peer.Role);

    private static void Check(GameEnvelope frame)
    {
        if (frame is not { Version: Version, PayloadVersion: 1, AssignmentRevision: > 0 } ||
            !Valid(frame.Source) || !Valid(frame.Target) || frame.Source.Scope != frame.Target.Scope ||
            frame.MessageId == Guid.Empty || frame.CorrelationId == Guid.Empty || frame.Deadline == default ||
            frame.Payload.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Unsupported or incomplete Game Host envelope.");

        bool routing = (frame.Kind, frame.Source.Role, frame.Target.Role) switch
        {
            ("population.region-sample", PeerRole.GameHost, PeerRole.Population) or
            ("population.accepted", PeerRole.Population, PeerRole.GameHost) =>
                frame is { Sequence: > 0, Step: > 0, Generation: > 0, OperationId: null },
            ("population.query", PeerRole.Orchestrator, PeerRole.Agent) or
            ("population.query", PeerRole.Agent, PeerRole.Population) or
            ("population.result", PeerRole.Population, PeerRole.Agent) or
            ("population.result", PeerRole.Agent, PeerRole.Orchestrator) =>
                frame is { Sequence: null, Step: null, Generation: > 0, OperationId: null },
            ("host.restart" or "host.lookup", PeerRole.Orchestrator, PeerRole.Agent) or
            ("host.result", PeerRole.Agent, PeerRole.Orchestrator) =>
                frame is { Sequence: null, Step: null, Generation: > 0, OperationId: { } id } && id != Guid.Empty,
            ("directory.snapshot" or "directory.delta", PeerRole.Agent, PeerRole.Orchestrator) =>
                frame is { Sequence: > 0, Step: null, Generation: null, OperationId: null },
            ("service.hello", PeerRole.GameHost or PeerRole.Population, PeerRole.Agent) =>
                frame is { Sequence: > 0, Step: null, Generation: > 0, OperationId: null },
            ("service.probe", PeerRole.Agent, PeerRole.GameHost or PeerRole.Population) =>
                frame is { Sequence: null, Step: null, Generation: > 0, OperationId: null },
            ("directory.boot", PeerRole.Agent, PeerRole.Orchestrator) or
            ("directory.open", PeerRole.Orchestrator, PeerRole.Agent) =>
                frame is { Sequence: null, Step: null, Generation: null, OperationId: null },
            _ => false
        };
        if (!routing) throw new InvalidDataException("Unknown Game Host message or forbidden route.");
    }

    /// <summary>Pass identities from the authenticated channel. Check again immediately before dispatch.</summary>
    public static void Validate(GameEnvelope frame, PeerIdentity sender, PeerIdentity receiver, DateTimeOffset now)
    {
        Check(frame);
        if (frame.Source != sender || frame.Target != receiver || frame.Deadline <= now ||
            frame.Deadline - now > TimeSpan.FromMinutes(1))
            throw new InvalidDataException("Game Host peer or deadline does not match.");
    }

    public static byte[] Encode(GameEnvelope frame)
    {
        Check(frame);
        try
        {
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(frame, Options);
            if (data.Length > MaxFrameBytes) throw new InvalidDataException("Game Host frame is too large.");
            // JsonElement.WriteTo preserves duplicate keys from an external DOM.
            using var checkedJson = JsonDocument.Parse(data, new JsonDocumentOptions
                { AllowDuplicateProperties = false, MaxDepth = Options.MaxDepth });
            return data;
        }
        catch (JsonException ex) { throw new InvalidDataException("Malformed Game Host frame.", ex); }
    }

    public static GameEnvelope Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is 0 or > MaxFrameBytes) throw new InvalidDataException("Invalid Game Host frame length.");
        if (!System.Text.Unicode.Utf8.IsValid(bytes)) throw new InvalidDataException("Invalid UTF-8 frame.");
        try
        {
            var frame = JsonSerializer.Deserialize<GameEnvelope>(bytes, Options)
                ?? throw new InvalidDataException("Missing Game Host envelope.");
            Check(frame);
            return frame;
        }
        catch (JsonException ex) { throw new InvalidDataException("Malformed Game Host frame.", ex); }
    }

    public static JsonElement WritePayload<T>(T value) where T : class =>
        JsonSerializer.SerializeToElement(value, Options);

    public static T ReadPayload<T>(GameEnvelope frame) where T : class
    {
        Check(frame);
        try
        {
            return frame.Payload.Deserialize<T>(Options) ?? throw new InvalidDataException("Missing Game Host payload.");
        }
        catch (JsonException ex) { throw new InvalidDataException("Invalid Game Host payload.", ex); }
    }
}
