using FourOpen.Communication.GameHost;
using FourOpen.Game.Configuration;
using FourOpen.Game.Runtime;

namespace FourOpen.Game.Host;

/// <summary>Initial fixed layout. Capacity for one region per channel. The control process
/// must independently check placement and total node capacity before starting a host.</summary>
public sealed record GameHostProfile(GameScope Scope, IReadOnlyList<byte> Channels, RegionLimits Limits,
    TimeSpan TargetStep)
{
    public static GameHostProfile Read(string yaml, string node)
    {
        var world = GameWorldManifest.Read(yaml);
        if (!world.Spec.Placement.EligibleNodes.Contains(node, StringComparer.Ordinal))
            throw new InvalidDataException("This node is not eligible for the requested world.");

        var runtime = world.Spec.Runtime;
        var queue = runtime.Mailbox;
        var channels = Array.AsReadOnly(world.Spec.Channels);
        // reserve slots and their proportional share of bytes from the same YAML ceiling;
        // put any remainder into the ordinary queue. Dividing first avoids overflow.
        int ordinary = queue.MaxMessagesPerRegion - queue.ReservedCompletionSlots;
        long reservation = queue.MaxBytesPerRegion / queue.MaxMessagesPerRegion * queue.ReservedCompletionSlots;
        long ordinaryBytes = queue.MaxBytesPerRegion - reservation;
        var limits = new RegionLimits
        {
            Workers = runtime.WorkerThreads,
            MaxRegions = channels.Count,
            MaxItems = ordinary,
            MaxBytes = ordinaryBytes,
            HostItems = checked(ordinary * channels.Count),
            HostBytes = checked(ordinaryBytes * channels.Count),
            MaxCompletions = queue.ReservedCompletionSlots,
            CompletionBytes = reservation,
            MaxBatchItems = runtime.MaxMessagesPerTurn
        };
        return new(new(world.Metadata.Environment, world.Metadata.Name), channels, limits,
            TimeSpan.FromMilliseconds(world.Spec.Simulation.TargetStepMs));
    }
}
