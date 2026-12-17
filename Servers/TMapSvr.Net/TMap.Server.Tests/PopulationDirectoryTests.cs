using System.Text.Json;
using FourOpen.Game;
using FourOpen.Game.Population;
using Xunit;

namespace TMap.Server.Tests;

public class PopulationDirectoryTests
{
    private static readonly EntitySpace Space = new(1, 1, 1, 1, "europe", "lab");
    private static readonly RegionAssignment A = new("R10", "A", 1);
    private static readonly RegionAssignment B = new("R20", "B", 1);
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(15);
    private static DateTimeOffset At(int second) => DateTimeOffset.UnixEpoch.AddSeconds(second);

    private static RegionPopulationSample Sample(RegionAssignment assignment, int count = 10) =>
        new(Space, 1, assignment, 1, At(0), count);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ReplayAllStepsInOrder(bool otherWorld, bool otherChannel)
    {
        using var data = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Population.v1.cases.json")));
        var root = data.RootElement;
        Assert.Equal("4open.test.population.v1", root.GetProperty("format").GetString());
        var columns = root.GetProperty("columns");
        Assert.Equal("region,owner,generation", string.Join(',', columns.GetProperty("assignment").EnumerateArray()));
        Assert.Equal("layout,region,owner,generation,sequence,observedAt,activePlayers",
            string.Join(',', columns.GetProperty("sample").EnumerateArray()));
        Assert.Equal("status,knownPlayers,coveredRegions,expectedRegions",
            string.Join(',', columns.GetProperty("expect").EnumerateArray()));

        var scope = root.GetProperty("scope");
        var space = new EntitySpace(scope.GetProperty("channel").GetByte(), scope.GetProperty("map").GetUInt16(),
            scope.GetProperty("instance").GetUInt32(), scope.GetProperty("group").GetUInt16(),
            scope.GetProperty("world").GetString(), scope.GetProperty("environment").GetString());
        if (otherWorld) space = space with { World = "asia" };
        if (otherChannel) space = space with { Channel = 2 };
        var clock = root.GetProperty("clock");
        Assert.Equal("seconds", clock.GetProperty("unit").GetString());
        PopulationDirectory Start() => new(space, TimeSpan.FromSeconds(clock.GetProperty("maxAge").GetInt32()),
            TimeSpan.FromSeconds(clock.GetProperty("skew").GetInt32()));
        var directory = Start();
        int stepNumber = 0;
        foreach (var step in root.GetProperty("steps").EnumerateArray())
        {
            string id = $"P{++stepNumber:00}";
            Assert.Equal(id, step.GetProperty("id").GetString());
            var now = At(step.GetProperty("at").GetInt32());
            if (step.TryGetProperty("restart", out var restart) && restart.GetBoolean()) directory = Start();
            if (step.TryGetProperty("assign", out var assignments))
            {
                var regions = assignments.EnumerateArray().Select(a =>
                    new RegionAssignment(a[0].GetString()!, a[1].GetString()!, a[2].GetInt64())).ToArray();
                Assert.True(directory.ApplyLayout(step.GetProperty("layout").GetInt64(), regions), id);
            }
            else if (step.TryGetProperty("sample", out var s))
            {
                var assignment = new RegionAssignment(s[1].GetString()!, s[2].GetString()!, s[3].GetInt64());
                var sample = new RegionPopulationSample(space, s[0].GetInt64(), assignment, s[4].GetInt64(),
                    At(s[5].GetInt32()), s[6].GetInt32());
                directory.TryAccept(assignment.Owner, sample, now);
            }
            else if (step.TryGetProperty("directoryUnavailable", out var unavailable) && unavailable.GetBoolean())
                directory.MarkUnavailable();
            else Assert.True(step.GetProperty("tick").GetBoolean(), id);

            var expected = step.GetProperty("expect");
            var actual = directory.Read(now);
            Assert.Equal((id, expected[0].GetString(), expected[1].Deserialize<long?>(),
                    expected[2].Deserialize<int?>(), expected[3].Deserialize<int?>()),
                (id, actual.Status.ToString(), actual.KnownPlayers, actual.CoveredRegions, actual.ExpectedRegions));
        }
        Assert.Equal(21, stepNumber);
    }

    [Fact]
    public void RequiresAuthenticatedOwnerAndExactAddressEvenForIdenticalRegionNames()
    {
        var directory = new PopulationDirectory(Space, Lifetime);
        Assert.True(directory.ApplyLayout(1, [A, B]));
        var sample = Sample(A);
        Assert.False(directory.TryAccept("B", sample, At(0)));
        Assert.False(directory.TryAccept("a", sample, At(0)));
        Assert.False(directory.TryAccept("B", sample with { Assignment = A with { Owner = "B" } }, At(0)));
        Assert.False(directory.TryAccept("A", sample with { Assignment = A with { Region = "r10" } }, At(0)));
        foreach (var other in new[]
        {
            Space with { Environment = "prod" }, Space with { World = "asia" }, Space with { GroupId = 2 },
            Space with { Channel = 2 }, Space with { MapId = 2 }, Space with { InstanceId = 2 }
        })
            Assert.False(directory.TryAccept("A", sample with { Scope = other }, At(0)));
        Assert.Equal(new PopulationSnapshot(PopulationStatus.Empty, null, 0, 2, null), directory.Read(At(0)));
        Assert.True(directory.TryAccept("A", sample, At(0)));
    }

    [Fact]
    public void OnlyAnAuthoritativeSnapshotCanBridgeALayoutGapOrRestoreAvailability()
    {
        var directory = new PopulationDirectory(Space, Lifetime);
        var unknown = new PopulationSnapshot(PopulationStatus.Unknown, null, null, null, null);
        Assert.Equal(unknown, directory.Read(At(0)));
        Assert.False(directory.TryAccept("A", Sample(A), At(0)));
        Assert.True(directory.ApplyLayout(1, [A]));
        Assert.True(directory.TryAccept("A", Sample(A), At(0)));
        var future = Sample(A) with { Layout = 4, Sequence = 2, ObservedAt = At(1) };
        Assert.False(directory.TryAccept("A", future, At(1)));
        directory.MarkUnavailable();
        Assert.False(directory.TryAccept("A", future, At(1)));
        Assert.Equal(unknown, directory.Read(At(1)));
        Assert.True(directory.ApplyLayout(4, [B, A]));
        Assert.Equal(new PopulationSnapshot(PopulationStatus.Partial, 10, 1, 2, TimeSpan.FromSeconds(2)), directory.Read(At(2)));
        Assert.False(directory.TryAccept("A", future with { Layout = 1 }, At(2)));
        Assert.False(directory.TryAccept("A", future with { Sequence = 1 }, At(2)));
        Assert.True(directory.TryAccept("A", future, At(2)));
        directory.MarkUnavailable();
        Assert.False(directory.ApplyLayout(1, [A]));
        Assert.Equal(unknown, directory.Read(At(3)));
        Assert.True(directory.ApplyLayout(4, [A, B]));
        Assert.Equal(TimeSpan.FromSeconds(2), directory.Read(At(3)).OldestAge);
    }

    [Fact]
    public void RejectsConflictingLayoutsAtomicallyAndResetsSequenceOnlyOnReassignment()
    {
        var directory = new PopulationDirectory(Space, Lifetime);
        Assert.False(directory.ApplyLayout(0, [A]));
        var original = new[] { A, B };
        Assert.True(directory.ApplyLayout(1, original));
        original[0] = B;
        Assert.True(directory.TryAccept("A", Sample(A) with { Sequence = long.MaxValue }, At(0)));
        var replacement = A with { Owner = "C", Generation = 2 };
        Assert.False(directory.ApplyLayout(1, [replacement, B]));
        Assert.False(directory.ApplyLayout(1, [A]));
        Assert.False(directory.ApplyLayout(2, [replacement, B, B]));
        Assert.False(directory.ApplyLayout(2, [replacement, B with { Owner = "C" }]));
        Assert.False(directory.ApplyLayout(2, [A with { Generation = 0 }]));
        Assert.False(directory.ApplyLayout(2, [A with { Region = " " }]));
        Assert.False(directory.ApplyLayout(2, [A with { Owner = "" }]));
        Assert.Equal(new PopulationSnapshot(PopulationStatus.Partial, 10, 1, 2, TimeSpan.Zero), directory.Read(At(0)));
        Assert.True(directory.ApplyLayout(2, [replacement]));
        Assert.False(directory.ApplyLayout(3, [A]));
        Assert.False(directory.TryAccept("A", Sample(A) with { Layout = 2 }, At(1)));
        Assert.True(directory.TryAccept("C", Sample(replacement) with { Layout = 2 }, At(1)));
        Assert.True(directory.ApplyLayout(3, []));
        Assert.Equal(new PopulationSnapshot(PopulationStatus.Empty, null, 0, 0, null), directory.Read(At(1)));
        Assert.True(directory.ApplyLayout(4, [replacement]));
        Assert.False(directory.TryAccept("C", Sample(replacement) with { Layout = 2 }, At(1)));
        Assert.Null(directory.Read(At(1)).KnownPlayers);
    }

    [Fact]
    public void ExpiryDoesNotResetSequenceAndClockRollbackCannotResurrectAnObservation()
    {
        var directory = new PopulationDirectory(Space, Lifetime);
        Assert.True(directory.ApplyLayout(1, [A]));
        var sample = Sample(A) with { Sequence = 8, ObservedAt = At(2) };
        Assert.False(directory.TryAccept("A", sample with { Sequence = 0 }, At(2)));
        Assert.True(directory.TryAccept("A", sample, At(6)));
        Assert.False(directory.TryAccept("A", sample with { Sequence = 9, ObservedAt = At(1) }, At(7)));
        Assert.False(directory.TryAccept("A", sample with { ObservedAt = At(12), ActivePlayers = 30 }, At(12)));
        Assert.Equal(Lifetime - TimeSpan.FromTicks(1), directory.Read(At(17).AddTicks(-1)).OldestAge);
        Assert.Null(directory.Read(At(17)).KnownPlayers);
        Assert.Null(directory.Read(At(12)).KnownPlayers);
        Assert.False(directory.TryAccept("A", sample with { Sequence = 7, ObservedAt = At(18) }, At(18)));
        Assert.False(directory.TryAccept("A", sample with { Sequence = 99, ObservedAt = At(3) }, At(18)));
        Assert.True(directory.TryAccept("A", sample with { Sequence = 10, ObservedAt = At(18) }, At(18)));
    }

    [Fact]
    public void BoundsClockSkewAndIncludesTransitTimeInOldestAge()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PopulationDirectory(Space, TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PopulationDirectory(Space, Lifetime, -Lifetime));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PopulationDirectory(Space, Lifetime, Lifetime));
        var directory = new PopulationDirectory(Space, Lifetime, TimeSpan.FromSeconds(2));
        Assert.True(directory.ApplyLayout(1, [A, B]));
        var ahead = Sample(A, int.MaxValue) with { ObservedAt = At(12).ToOffset(TimeSpan.FromHours(5)) };
        Assert.False(directory.TryAccept("A", ahead with { ObservedAt = At(12).AddTicks(1) }, At(10)));
        Assert.True(directory.TryAccept("A", ahead, At(10)));
        Assert.Equal(TimeSpan.Zero, directory.Read(At(10)).OldestAge);
        Assert.True(directory.TryAccept("B", Sample(B, int.MaxValue), At(10)));
        Assert.Equal(new PopulationSnapshot(PopulationStatus.Complete, 2L * int.MaxValue, 2, 2, TimeSpan.FromSeconds(12)),
            directory.Read(At(10)));
        Assert.Equal(new PopulationSnapshot(PopulationStatus.Partial, int.MaxValue, 1, 2, TimeSpan.FromSeconds(3)),
            directory.Read(At(13)));
        Assert.Null(directory.Read(At(25)).KnownPlayers);
    }

    [Fact]
    public void ConcurrentPublishersCannotReplaceANewerAbsoluteCountOrDoubleCountARegion()
    {
        var directory = new PopulationDirectory(Space, Lifetime);
        Assert.True(directory.ApplyLayout(1, [A, B]));
        Parallel.For(1, 1001, i =>
        {
            var region = i % 2 == 0 ? A : B;
            directory.TryAccept(region.Owner, Sample(region, i) with { Sequence = i }, At(0));
        });
        Assert.Equal(new PopulationSnapshot(PopulationStatus.Complete, 1999, 2, 2, TimeSpan.Zero), directory.Read(At(0)));
    }
}
