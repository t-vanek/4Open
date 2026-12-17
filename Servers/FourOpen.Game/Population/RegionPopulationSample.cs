namespace FourOpen.Game.Population;

/// <summary>Changing owner or region boundaries requires a new generation.</summary>
public readonly record struct RegionAssignment(string Region, string Owner, long Generation);

/// <summary>An absolute count of active main players after a completed region step.</summary>
public sealed record RegionPopulationSample(EntitySpace Scope, long Layout, RegionAssignment Assignment,
    long Sequence, DateTimeOffset ObservedAt, int ActivePlayers)
{
    public const string MessageType = "population.region-sample";
    public const int Version = 1;
}

public enum PopulationStatus { Unknown, Empty, Partial, Complete }

/// <summary>OldestAge is the upper bound on the age of the oldest included observation.
/// A known count of zero requires at least one fresh report.</summary>
public readonly record struct PopulationSnapshot(PopulationStatus Status, long? KnownPlayers,
    int? CoveredRegions, int? ExpectedRegions, TimeSpan? OldestAge);
