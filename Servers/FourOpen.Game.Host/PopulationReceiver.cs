using System.Text.Json;
using FourOpen.Communication.GameHost;
using FourOpen.Game.Population;

namespace FourOpen.Game.Host;

/// <summary>One receiver per map directory, shared across authenticated connections.
/// The assignment revision and map layout are independent clocks.</summary>
public sealed class PopulationReceiver(PopulationDirectory directory)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (long Generation, long Step)> _last = new(StringComparer.Ordinal);

    public static GameEnvelope Create(RegionPopulationSample sample, long step, PeerIdentity sender,
        PeerIdentity receiver, long assignmentRevision, DateTimeOffset deadline)
    {
        if (sender.Role != PeerRole.GameHost || receiver.Role != PeerRole.Population ||
            sender.Scope != receiver.Scope || !Matches(sender, sample))
            throw new InvalidDataException("Population sample does not belong to this route.");

        var id = Guid.NewGuid();
        return new(GameWire.Version, RegionPopulationSample.MessageType, RegionPopulationSample.Version,
            sender, receiver, id, id, deadline, assignmentRevision, JsonSerializer.SerializeToElement(sample),
            Sequence: sample.Sequence, Step: step, Generation: sample.Assignment.Generation);
    }

    /// <summary>Use the channel's authenticated identities and the current assignment from
    /// the local registry. A rejected packet cannot advance either ordering counter.</summary>
    public bool TryAccept(GameEnvelope frame, PeerIdentity sender, PeerIdentity receiver,
        long assignmentRevision, RegionAssignment expected, DateTimeOffset now)
    {
        RegionPopulationSample sample;
        try
        {
            GameWire.Validate(frame, sender, receiver, now);
            if (frame.Kind != RegionPopulationSample.MessageType || frame.PayloadVersion != RegionPopulationSample.Version ||
                frame.AssignmentRevision != assignmentRevision || frame.Generation != expected.Generation)
                return false;
            sample = GameWire.ReadPayload<RegionPopulationSample>(frame);
        }
        catch (InvalidDataException) { return false; }

        if (frame.Step is not long step || frame.Sequence != sample.Sequence || sample.Assignment != expected ||
            string.IsNullOrWhiteSpace(expected.Region) || !Matches(sender, sample)) return false;
        lock (_gate)
        {
            // Keep one step per region. A new generation replaces its predecessor only
            // after directory validation of the full map address, layout, sequence and age.
            if (_last.TryGetValue(expected.Region, out var last) && (expected.Generation < last.Generation ||
                expected.Generation == last.Generation && step <= last.Step)) return false;
            if (!directory.TryAccept(sender.Id, sample, now)) return false;
            _last[expected.Region] = (expected.Generation, step);
            return true;
        }
    }

    private static bool Matches(PeerIdentity sender, RegionPopulationSample sample) =>
        sample.Assignment.Owner == sender.Id && sample.Scope.Environment == sender.Scope.Environment &&
        sample.Scope.World == sender.Scope.World;
}
