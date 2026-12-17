using FourOpen.Communication.GameHost;
using FourOpen.Game;
using FourOpen.Game.Host;
using FourOpen.Game.Population;

namespace FourOpen.Communication.Tests;

public sealed class PopulationChannelTests
{
    private static readonly GameScope Scope = new("lab", "europe");
    private static readonly EntitySpace Map = new(1, 2, 3, 4, Scope.World, Scope.Environment);
    private static readonly RegionAssignment West = new("R10", "host-a", 1);
    private static readonly RegionAssignment East = new("R20", "host-b", 1);
    private static DateTimeOffset At(int second) => DateTimeOffset.UnixEpoch.AddSeconds(second);
    private static PopulationDirectory Create(EntitySpace space, int skew = 0) =>
        new(space, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(skew));
    private static PopulationChannel Channel(params PopulationDirectory[] maps) =>
        new(Scope, Map.Channel, maps.ToDictionary(map => map.Scope));
    private static void Report(PopulationDirectory map, RegionAssignment region, int count,
        int second = 0, long layout = 1) =>
        Assert.True(map.TryAccept(region.Owner, new(map.Scope, layout, region, 1, At(second), count), At(second)));

    [Fact]
    public void SplitChangesCoverageAndOnlyFreshReportsContributeToTheOldestAge()
    {
        var first = Create(Map);
        var second = Create(Map with { MapId = 3 });
        var channel = Channel(first, second);
        Assert.True(first.ApplyLayout(1, [West]));
        Assert.True(second.ApplyLayout(1, [East]));
        Report(first, West, 120);
        Report(second, East, 80);
        Assert.Equal(new PopulationSnapshot(PopulationStatus.Complete, 200, 2, 2, TimeSpan.Zero), channel.Read(At(0)));

        var north = new RegionAssignment("R11", West.Owner, 2);
        var south = new RegionAssignment("R12", West.Owner, 2);
        Assert.True(first.ApplyLayout(2, [north, south]));
        Assert.False(first.TryAccept(West.Owner, new(Map, 1, West, 2, At(1), 120), At(1)));
        Assert.Equal(new PopulationSnapshot(PopulationStatus.Partial, 80, 1, 3, TimeSpan.FromSeconds(1)), channel.Read(At(1)));
        Report(first, north, 35, second: 3, layout: 2);
        Report(first, south, 85, second: 5, layout: 2);
        Assert.Equal(new PopulationSnapshot(PopulationStatus.Complete, 200, 3, 3, TimeSpan.FromSeconds(5)), channel.Read(At(5)));
        Assert.Equal(new PopulationSnapshot(PopulationStatus.Partial, 120, 2, 3, TimeSpan.FromSeconds(12)), channel.Read(At(15)));
    }

    [Fact]
    public void KnownEmptyLayoutMissingReportsAndReportedZeroRemainDistinct()
    {
        var empty = new PopulationSnapshot(PopulationStatus.Empty, null, 0, 0, null);
        Assert.Equal(empty, Channel().Read(At(0)));
        var map = Create(Map);
        var channel = Channel(map);
        Assert.True(map.ApplyLayout(1, []));
        Assert.Equal(empty, channel.Read(At(0)));
        Assert.True(map.ApplyLayout(2, [West, East]));
        Assert.Equal(new PopulationSnapshot(PopulationStatus.Empty, null, 0, 2, null), channel.Read(At(0)));
        Report(map, West, 0, layout: 2);
        Assert.Equal(new PopulationSnapshot(PopulationStatus.Partial, 0, 1, 2, TimeSpan.Zero), channel.Read(At(0)));
        Report(map, East, 0, layout: 2);
        Assert.Equal(new PopulationSnapshot(PopulationStatus.Complete, 0, 2, 2, TimeSpan.Zero), channel.Read(At(0)));
    }

    [Fact]
    public void UnavailableMapHidesTheEstimateButDoesNotPauseExpiryOfOtherMaps()
    {
        var first = Create(Map);
        var second = Create(Map with { MapId = 3 });
        var channel = Channel(first, second);
        var unknown = new PopulationSnapshot(PopulationStatus.Unknown, null, null, null, null);
        Assert.True(second.ApplyLayout(1, [East]));
        Report(second, East, 20);
        Assert.Equal(unknown, channel.Read(At(0)));
        Assert.True(first.ApplyLayout(1, [West]));
        Report(first, West, 10);
        first.MarkUnavailable();
        Assert.Equal(unknown, channel.Read(At(1)));
        Assert.Equal(unknown, channel.Read(At(15)));
        Assert.True(first.ApplyLayout(1, [West]));
        Assert.Equal(new PopulationSnapshot(PopulationStatus.Empty, null, 0, 2, null), channel.Read(At(14)));
    }

    [Fact]
    public void WorldEnvironmentAndChannelIsolateIdenticalIdsButInstancesAndGroupsAccumulate()
    {
        var first = Create(Map, skew: 2);
        var instance = Create(Map with { InstanceId = 9 });
        var group = Create(Map with { GroupId = 7 });
        var other = Create(Map with { Channel = 2 });
        var world = Create(Map with { World = "asia" });
        var environment = Create(Map with { Environment = "prod" });
        var maps = new[] { first, instance, group, other, world, environment }.ToDictionary(map => map.Scope);
        var channel = new PopulationChannel(Scope, Map.Channel, maps);
        foreach (var map in maps.Values) Assert.True(map.ApplyLayout(1, [West]));
        Report(first, West, 10);
        Report(instance, West, int.MaxValue);
        Report(group, West, int.MaxValue);
        Report(other, West, 20);
        Report(world, West, 30);
        environment.MarkUnavailable();
        Assert.Equal(20, new PopulationChannel(Scope, 2, maps).Read(At(0)).KnownPlayers);
        Assert.Equal(30, new PopulationChannel(Scope with { World = "asia" }, 1, maps).Read(At(0)).KnownPlayers);
        maps.Clear();
        const long both = 2L * int.MaxValue;
        Assert.Equal(new PopulationSnapshot(PopulationStatus.Complete, both + 10, 3, 3, TimeSpan.FromSeconds(2)), channel.Read(At(0)));
        Assert.Equal(new PopulationSnapshot(PopulationStatus.Partial, both, 2, 3, TimeSpan.FromSeconds(13)), channel.Read(At(13)));
    }

    [Fact]
    public void RejectsTheSameDirectoryUnderTwoMapAddresses()
    {
        var map = Create(Map);
        var maps = new Dictionary<EntitySpace, PopulationDirectory> { [Map] = map, [Map with { MapId = 3 }] = map };
        Assert.Throws<ArgumentException>(() => new PopulationChannel(Scope, 1, maps));
    }
}
