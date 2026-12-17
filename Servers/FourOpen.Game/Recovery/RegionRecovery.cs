using FourOpen.Game.Runtime;

namespace FourOpen.Game.Recovery;

/// <summary>
/// Single-writer projection for the P3 movement example. Each occurrence represents an active
/// main player. There is no inventory, mailbox, random decision or outstanding operation in
/// this stream. Snapshot only between committed inputs. Shared stores remain authoritative.
/// </summary>
public sealed class RegionRecovery
{
    private readonly MovementStream _stream;
    private readonly Dictionary<CharacterId, PlayerLocation> _players = [];
    private readonly HashSet<EntityId> _entities = [];
    private readonly Dictionary<Guid, MovementReceipt> _receipts = [];
    private readonly Dictionary<RegionKey, PopulationCheckpoint> _population = [];

    private sealed record RegionState(int SchemaVersion, Guid WorldId, string StreamId, long Generation,
        long LayoutVersion, RegionArea[] Areas, long Sequence, long Step, long ElapsedMs,
        PlayerLocation[] Players, PopulationCheckpoint[] Reporters, MovementReceipt[] Receipts);

    public RegionRecovery(MovementStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _stream = stream;
        foreach (var area in stream.Areas)
            _population.Add(area.Key, new(area.Key, new(1, null), 0, PopulationCheckpoint.PeriodMs));
    }

    public Guid WorldId => _stream.WorldId;
    public string StreamId => _stream.StreamId;
    public long Generation => _stream.Generation;
    public long LayoutVersion => _stream.LayoutVersion;
    public long Sequence { get; private set; }
    public long Step { get; private set; }
    public long ElapsedMs { get; private set; }
    public PlayerLocation? Find(CharacterId character) => _players.GetValueOrDefault(character);
    public MovementReceipt? Receipt(Guid operationId) => _receipts.GetValueOrDefault(operationId);
    public PopulationCheckpoint Population(RegionKey key) => _population.GetValueOrDefault(key) ??
        throw new InvalidDataException("Unknown or stale region assignment.");

    public int ActivePlayers(RegionKey key)
    {
        _ = Population(key); // an obsolete assignment must not publish a misleading zero
        return _players.Values.Count(p => p.Owner == key);
    }

    /// <summary>Prepare without mutating the durable projection. The caller appends the event
    /// conditionally at ExpectedSequence, then invokes Apply after commit. A retry of the same
    /// input retains its original sequence, even across a restart and an intervening upgrade.</summary>
    public MovementEvent PrepareMove(Guid operationId, CharacterId character, EntityId entity,
        Position position, long step, long elapsedMs, DateTimeOffset occurredAt, int? reporterVersion = null)
    {
        var owner = _stream.OwnerOf(position);
        var prior = Receipt(operationId);
        long sequence = prior?.Sequence ?? checked(Sequence + 1);
        var move = new MovementEvent(1, WorldId, StreamId, Generation, LayoutVersion, sequence - 1,
            sequence, operationId, 0, step, elapsedMs, occurredAt.ToUniversalTime(), character, entity,
            position, owner, reporterVersion ?? prior?.ReporterVersion ?? Population(owner).State.Version);
        Validate(move);
        return move;
    }

    private MovementReceipt? Validate(MovementEvent move)
    {
        move.Validate();
        if (move.WorldId != WorldId || move.StreamId != StreamId || move.Generation != Generation ||
            move.LayoutVersion != LayoutVersion || move.Owner != _stream.OwnerOf(move.Position))
            throw new InvalidDataException("Movement belongs to a different stream, layout or owner.");
        var receipt = new MovementReceipt(move.OperationId, move.Sequence, move.Owner.Name,
            move.ReporterVersion, RecoveryJson.Digest(move));
        if (Receipt(move.OperationId) is { } prior)
        {
            if (prior != receipt) throw new InvalidDataException("Operation ID reused for different movement.");
            return null;
        }
        if (move.ExpectedSequence != Sequence || move.Step <= Step || move.ElapsedMs < ElapsedMs ||
            move.ReporterVersion < Population(move.Owner).State.Version)
            throw new InvalidDataException("Missing, stale or incompatible movement step.");
        if (Find(move.Character) is { } player ? player.Entity != move.Entity : _entities.Contains(move.Entity))
            throw new InvalidDataException("Movement changed the character's occurrence.");
        return receipt;
    }

    /// <returns>False for an identical, already confirmed movement.</returns>
    public bool Apply(MovementEvent move)
    {
        if (Validate(move) is not { } receipt) return false;
        _receipts.Add(move.OperationId, receipt);
        _entities.Add(move.Entity);
        _players[move.Character] = new(move.Character, move.Entity, move.Position, move.Owner);
        Sequence = move.Sequence;
        Step = move.Step;
        ElapsedMs = move.ElapsedMs;
        foreach (var area in _stream.Areas)
        {
            var reporter = Population(area.Key);
            int version = area.Key == move.Owner ? move.ReporterVersion : reporter.State.Version;
            bool due = ElapsedMs >= reporter.NextDueMs;
            if (due || version != reporter.State.Version)
                _population[area.Key] = reporter.Close(ElapsedMs, due ? ActivePlayers(area.Key) : 0, version);
        }
        return true;
    }

    public byte[] Snapshot() => RecoveryJson.Encode(new RegionState(1, WorldId, StreamId, Generation,
        LayoutVersion, _stream.Areas.ToArray(), Sequence, Step, ElapsedMs,
        _players.Values.OrderBy(p => p.Character.Value).ToArray(),
        _stream.Areas.Select(a => Population(a.Key)).ToArray(),
        _receipts.Values.OrderBy(r => r.Sequence).ToArray()));

    /// <summary>Build a private projection and publish it only on a complete recovery. On
    /// InvalidDataException the owner must retry from an older verified base with its full tail
    /// or keep the area suspended. Never assume that the last record received is the head.</summary>
    public static RegionRecovery Restore(MovementStream stream, byte[]? snapshot, IEnumerable<byte[]> tail,
        long confirmedSequence)
    {
        var result = new RegionRecovery(stream);
        if (snapshot != null) result.Load(RecoveryJson.Decode<RegionState>(snapshot));
        foreach (var bytes in tail)
        {
            var move = MovementEvent.Decode(bytes);
            if (move.ExpectedSequence != result.Sequence || move.Sequence > confirmedSequence || !result.Apply(move))
                throw new InvalidDataException("The movement tail is not contiguous.");
        }
        if (result.Sequence != confirmedSequence)
            throw new InvalidDataException("Recovery did not reach the confirmed stream head.");
        return result;
    }

    private void Load(RegionState state)
    {
        if (state.SchemaVersion != 1 || state.WorldId != WorldId || state.StreamId != StreamId ||
            state.Generation != Generation || state.LayoutVersion != LayoutVersion ||
            !state.Areas.SequenceEqual(_stream.Areas) || state.Reporters.Length != state.Areas.Length ||
            state.Sequence != state.Receipts.LongLength || state.Step < state.Sequence ||
            state.ElapsedMs is < 0 or > long.MaxValue - PopulationCheckpoint.PeriodMs ||
            state.Players.Length > state.Sequence || (state.Players.Length == 0) != (state.Sequence == 0) ||
            state.Sequence == 0 && (state.Step != 0 || state.ElapsedMs != 0))
            throw new InvalidDataException("Stale, incompatible or incomplete region state.");

        foreach (var player in state.Players)
            if (player == null || player.Entity.Value == Guid.Empty || player.Character.Value == 0 ||
                player.Owner != _stream.OwnerOf(player.Position) || !_entities.Add(player.Entity) ||
                !_players.TryAdd(player.Character, player))
                throw new InvalidDataException("Invalid placement in movement snapshot.");

        var versions = state.Areas.ToDictionary(a => a.Key.Name, _ => 1, StringComparer.Ordinal);
        foreach (var receipt in state.Receipts)
        {
            if (receipt == null || receipt.OperationId == Guid.Empty || receipt.Sequence != _receipts.Count + 1L ||
                receipt.Fingerprint is not { Length: 64 } || !receipt.Fingerprint.All(char.IsAsciiHexDigit) ||
                !versions.TryGetValue(receipt.RegionName, out int version) ||
                receipt.ReporterVersion < version || receipt.ReporterVersion > 2 ||
                !_receipts.TryAdd(receipt.OperationId, receipt))
                throw new InvalidDataException("Missing or conflicting movement receipt.");
            versions[receipt.RegionName] = receipt.ReporterVersion;
        }
        long sampledPlayers = 0;
        for (int i = 0; i < state.Reporters.Length; i++)
        {
            var reporter = state.Reporters[i];
            if (reporter == null || reporter.Owner != state.Areas[i].Key ||
                reporter.State.Version != versions[reporter.Owner.Name] ||
                reporter.Sequence != state.Reporters[0].Sequence)
                throw new InvalidDataException("Unexpected reporter owner or version.");
            reporter.Validate(state.ElapsedMs, state.Sequence, state.Players.Length);
            sampledPlayers += reporter.State.LastActivePlayers ?? 0;
            _population[reporter.Owner] = reporter;
        }
        // All reporters in this stream share one clock. Movement admits players but never
        // removes them, so the last sample cannot count more than the current occurrences.
        if (sampledPlayers > state.Players.Length)
            throw new InvalidDataException("A reporter sample counts a player twice.");
        Sequence = state.Sequence;
        Step = state.Step;
        ElapsedMs = state.ElapsedMs;
    }
}
