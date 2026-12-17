using FourOpen.Communication;
using FourOpen.Communication.GameHost;
using FourOpen.Game.Population;

namespace FourOpen.Game.Host;

/// <summary>One channel's expected maps. Membership is fixed, each map's layout and samples remain live.</summary>
public sealed class PopulationChannel
{
    private readonly PopulationDirectory[] _maps;

    public PopulationChannel(GameScope scope, byte channel, IReadOnlyDictionary<EntitySpace, PopulationDirectory> maps)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(maps);
        if (!Names.Valid(scope.Environment) || !Names.Valid(scope.World))
            throw new ArgumentException("Expected a valid world and environment.", nameof(scope));

        var expected = new Dictionary<EntitySpace, PopulationDirectory>();
        foreach (var (space, map) in maps)
        {
            if (map == null || space != map.Scope)
                throw new ArgumentException("Map directory does not match its address.", nameof(maps));
            if (space.Environment != scope.Environment || space.World != scope.World || space.Channel != channel)
                continue;
            if (!expected.TryAdd(space, map))
                throw new ArgumentException("Duplicate map address.", nameof(maps));
        }
        _maps = [.. expected.Values];
    }

    public PopulationSnapshot Read(DateTimeOffset now)
    {
        long players = 0;
        int covered = 0, expected = 0;
        var oldest = TimeSpan.Zero;
        bool unknown = false;
        foreach (var map in _maps)
        {
            var sample = map.Read(now);
            // Advance every directory's expiry clock even when the channel cannot be reported.
            if (sample.Status == PopulationStatus.Unknown)
            {
                unknown = true;
                continue;
            }
            checked
            {
                players += sample.KnownPlayers.GetValueOrDefault();
                covered += sample.CoveredRegions.GetValueOrDefault();
                expected += sample.ExpectedRegions.GetValueOrDefault();
            }
            if (sample.OldestAge is { } age && age > oldest) oldest = age;
        }
        if (unknown) return new(PopulationStatus.Unknown, null, null, null, null);
        if (covered == 0) return new(PopulationStatus.Empty, null, 0, expected, null);
        return new(covered == expected ? PopulationStatus.Complete : PopulationStatus.Partial,
            players, covered, expected, oldest);
    }
}
