using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FourOpen.Game.Runtime;

namespace FourOpen.Game.Recovery;

/// <summary>One ordered movement stream for a map instance and its fixed local areas.</summary>
public sealed class MovementStream
{
    private readonly FixedRegionLayout _layout;

    public Guid WorldId { get; }
    public string StreamId { get; }
    public long Generation { get; }
    public long LayoutVersion { get; }
    public IReadOnlyList<RegionArea> Areas { get; }

    public MovementStream(Guid worldId, long generation, long layoutVersion, params RegionArea[] areas)
    {
        ArgumentNullException.ThrowIfNull(areas);
        if (worldId == Guid.Empty || generation <= 0 || layoutVersion <= 0 || areas.Length == 0)
            throw new ArgumentException("Missing movement stream identity, authority or layout.");
        var ordered = areas.OrderBy(a => a.Key.Name, StringComparer.Ordinal).ToArray();
        var scope = ordered[0].Key.Scope;
        var utf8 = new UTF8Encoding(false, true);
        foreach (var name in ordered.Select(a => a.Key.Name).Append(scope.World).Append(scope.Environment))
            if (name is not null) utf8.GetByteCount(name); // reject unpaired surrogates before JSON encoding
        _layout = new(scope, ordered.Max(a => a.End.X), ordered.Max(a => a.End.Z), ordered);
        WorldId = worldId;
        Generation = generation;
        LayoutVersion = layoutVersion;
        Areas = Array.AsReadOnly(ordered);
        // A fixed-order JSON tuple keeps null, empty strings and embedded delimiters distinct.
        // Layout and writer generations change without naming a new history.
        StreamId = "movement/" + RecoveryJson.Digest(new object?[] { worldId, scope.Environment,
            scope.World, scope.GroupId, scope.Channel, scope.MapId, scope.InstanceId });
    }

    internal RegionKey OwnerOf(Position position)
    {
        // GridCell preserves the old ushort conversion, so validate before it can wrap.
        if (!float.IsFinite(position.Y) || position.X is not (>= 0 and < 65536) ||
            position.Z is not (>= 0 and < 65536) || _layout.OwnerOf(position.Cell) is not { } key)
            throw new InvalidDataException("Position outside the fixed map.");
        return key;
    }
}

/// <summary>One accepted input produces one event and one closed movement step. Sequence is also
/// the durable input order. ElapsedMs is time in this simulation, independent of the host clock.</summary>
public sealed record MovementEvent(int SchemaVersion, Guid WorldId, string StreamId, long Generation,
    long LayoutVersion, long ExpectedSequence, long Sequence, Guid OperationId, int OperationIndex,
    long Step, long ElapsedMs, DateTimeOffset OccurredAt, CharacterId Character, EntityId Entity,
    Position Position, RegionKey Owner, int ReporterVersion)
{
    public byte[] Encode()
    {
        Validate();
        return RecoveryJson.Encode(this);
    }

    public static MovementEvent Decode(byte[] payload)
    {
        var move = RecoveryJson.Decode<MovementEvent>(payload);
        move.Validate();
        return move;
    }

    internal void Validate()
    {
        if (SchemaVersion != 1 || WorldId == Guid.Empty || string.IsNullOrEmpty(StreamId) ||
            Generation <= 0 || LayoutVersion <= 0 || Sequence <= 0 || ExpectedSequence != Sequence - 1 ||
            OperationId == Guid.Empty || OperationIndex != 0 || Step < Sequence ||
            ElapsedMs is < 0 or > long.MaxValue - PopulationCheckpoint.PeriodMs || OccurredAt == default ||
            Character.Value == 0 || Entity.Value == Guid.Empty || ReporterVersion is not (1 or 2) ||
            !float.IsFinite(Position.X) || !float.IsFinite(Position.Y) || !float.IsFinite(Position.Z))
            throw new InvalidDataException("Invalid or incompatible movement event.");
    }
}

public sealed record PlayerLocation(CharacterId Character, EntityId Entity, Position Position, RegionKey Owner);

/// <summary>The digest binds a retry to the original input, writer, order and result.</summary>
public sealed record MovementReceipt(Guid OperationId, long Sequence, string RegionName,
    int ReporterVersion, string Fingerprint);

internal static class RecoveryJson
{
    private sealed record Checked<T>(T Data, string Sha256);

    private static readonly JsonSerializerOptions Options = new()
    {
        AllowDuplicateProperties = false,
        IgnoreReadOnlyProperties = true, // omit computed cell and legacy grid keys
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        MaxDepth = 16
    };

    internal static string Digest<T>(T data) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data, Options)));

    internal static byte[] Encode<T>(T data) =>
        JsonSerializer.SerializeToUtf8Bytes(new Checked<T>(data, Digest(data)), Options);

    internal static T Decode<T>(byte[] payload) where T : class
    {
        try
        {
            var value = JsonSerializer.Deserialize<Checked<T>>(payload.AsSpan(), Options);
            if (value?.Data == null || value.Sha256 != Digest(value.Data))
                throw new InvalidDataException("Recovery checksum mismatch.");
            return value.Data;
        }
        catch (JsonException ex) { throw new InvalidDataException("Malformed recovery payload.", ex); }
    }
}
