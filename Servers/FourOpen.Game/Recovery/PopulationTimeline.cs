using System.Text;
using FourOpen.Game.Modules;
using FourOpen.Game.Runtime;

namespace FourOpen.Game.Recovery;

/// <summary>One writer closes consecutive reporter steps even when no player moves.
/// Simulation time may jump. Only a live close can return a command to the caller.</summary>
public sealed class PopulationTimeline : IDisposable
{
    private sealed record Frame(int SchemaVersion, Guid WorldId, long Generation, long Step, long ElapsedMs,
        int ActiveMainPlayers, PopulationCheckpoint Reporter);

    private readonly ModuleHost _host;
    private readonly Guid _worldId;
    private readonly long _generation;
    private readonly RegionKey _owner;
    private int _active;

    public long Step { get; private set; }
    public long ElapsedMs { get; private set; }
    public int TimerCount => _host.TimerCount;
    public int SubscriptionCount => _host.SubscriptionCount;
    public PopulationCheckpoint Checkpoint => new(_owner,
        _host.State ?? throw new ObjectDisposedException(nameof(PopulationTimeline)), _host.Sequence,
        _host.NextDueMs ?? throw new InvalidDataException("Missing reporter deadline."));

    public PopulationTimeline(Guid worldId, long generation, RegionKey owner, byte[]? trustedPublicKey = null)
        : this(Initial(worldId, generation, owner), trustedPublicKey, null) { }

    private PopulationTimeline(Frame frame, byte[]? trustedPublicKey, SignedModule? replacement)
    {
        (_worldId, _generation, _owner) = (frame.WorldId, frame.Generation, frame.Reporter.Owner);
        (Step, ElapsedMs, _active) = (frame.Step, frame.ElapsedMs, frame.ActiveMainPlayers);
        _host = frame.Reporter.Resume(trustedPublicKey, replacement);
    }

    private static Frame Initial(Guid worldId, long generation, RegionKey owner)
    {
        if (worldId == Guid.Empty || generation <= 0 || owner.Generation <= 0 || string.IsNullOrWhiteSpace(owner.Name))
            throw new InvalidDataException("Missing reporter world, authority or region.");
        // As in MovementStream, refuse unpaired surrogates before JSON could replace them.
        var utf8 = new UTF8Encoding(false, true);
        try
        {
            foreach (var name in new[] { owner.Name, owner.Scope.World, owner.Scope.Environment })
                if (name != null) utf8.GetByteCount(name);
        }
        catch (EncoderFallbackException ex) { throw new InvalidDataException("Invalid reporter identity.", ex); }
        return new(1, worldId, generation, 0, 0, 0, new(owner, new(1, null), 0, PopulationCheckpoint.PeriodMs));
    }

    public ModuleChange Replace(SignedModule package) => _host.Replace(package);
    public void Dispose() => _host.Dispose();

    /// <summary>Save the closed step before delivering its optional command. Older steps never publish.</summary>
    public PopulationCommand? CloseStep(long step, long elapsedMs, int activeMainPlayers)
    {
        ObjectDisposedException.ThrowIf(_host.SubscriptionCount == 0, this);
        if (step <= 0 || elapsedMs is < 0 or > long.MaxValue - PopulationCheckpoint.PeriodMs || activeMainPlayers < 0)
            throw new InvalidDataException("Invalid reporter step.");
        if (step < Step || step == Step && elapsedMs == ElapsedMs && activeMainPlayers == _active) return null;
        if (step - 1 != Step || elapsedMs < ElapsedMs)
            throw new InvalidDataException("Missing or conflicting reporter step.");
        var command = _host.CloseStep(elapsedMs, activeMainPlayers);
        (Step, ElapsedMs, _active) = (step, elapsedMs, activeMainPlayers);
        return command;
    }

    public byte[] Snapshot() =>
        RecoveryJson.Encode(new Frame(1, _worldId, _generation, Step, ElapsedMs, _active, Checkpoint));

    private static Frame Read(Frame expected, byte[] bytes)
    {
        var frame = RecoveryJson.Decode<Frame>(bytes);
        if (frame.SchemaVersion != 1 || frame.WorldId != expected.WorldId || frame.Generation != expected.Generation ||
            frame.Reporter == null || frame.Reporter.Owner != expected.Reporter.Owner ||
            frame.Step < 0 || frame.ActiveMainPlayers < 0 ||
            frame.ElapsedMs is < 0 or > long.MaxValue - PopulationCheckpoint.PeriodMs ||
            frame.Step == 0 && (frame.ElapsedMs != 0 || frame.ActiveMainPlayers != 0))
            throw new InvalidDataException("Stale or incompatible reporter snapshot.");
        // A departure between samples may leave the last published count above the current count.
        frame.Reporter.Validate(frame.ElapsedMs, frame.Step, int.MaxValue);
        return frame;
    }

    /// <summary>Use when the caller owns a single latest image and has no separate confirmed head.</summary>
    public static PopulationTimeline RestoreSnapshot(Guid worldId, long generation, RegionKey owner, byte[] snapshot,
        byte[]? trustedPublicKey = null, SignedModule? replacement = null) =>
        new(Read(Initial(worldId, generation, owner), snapshot), trustedPublicKey, replacement);

    /// <summary>Each tail item is the final snapshot of the next closed step. Verify the entire
    /// committed sequence as data before attaching the sole live timer and subscriber.</summary>
    public static PopulationTimeline Restore(Guid worldId, long generation, RegionKey owner, byte[]? snapshot,
        IEnumerable<byte[]> tail, long confirmedStep, byte[]? trustedPublicKey = null, SignedModule? replacement = null)
    {
        var head = Initial(worldId, generation, owner);
        if (snapshot != null) head = Read(head, snapshot);
        foreach (var bytes in tail)
        {
            var next = Read(head, bytes);
            int version = next.Reporter.State.Version;
            if (next.Step - 1 != head.Step || next.Step > confirmedStep || next.ElapsedMs < head.ElapsedMs ||
                version < head.Reporter.State.Version ||
                next.Reporter != head.Reporter.Close(next.ElapsedMs, next.ActiveMainPlayers, version))
                throw new InvalidDataException("Missing or inconsistent reporter step.");
            head = next;
        }
        if (head.Step != confirmedStep) throw new InvalidDataException("Reporter recovery did not reach the confirmed head.");
        return new(head, trustedPublicKey, replacement);
    }
}
