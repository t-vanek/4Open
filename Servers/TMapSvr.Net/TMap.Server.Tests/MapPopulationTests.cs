using System.Security.Cryptography;
using FourOpen.Game;
using FourOpen.Game.Modules;
using FourOpen.Game.Population;
using FourOpen.Game.Runtime;
using TMap.Protocol;
using TMap.Server.Map;
using Xunit;

namespace TMap.Server.Tests;

public class MapPopulationTests
{
    private static readonly EntitySpace Space = new(1, 0, GroupId: 1);
    private static readonly RegionArea West = new(new RegionKey(Space, "west"), new(0, 0), new(4, 8));
    private static readonly RegionArea East = new(new RegionKey(Space, "east"), new(4, 0), new(8, 8));
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void OneMapAndTwoAreasUseUniqueOwnersAtTheCellBoundary()
    {
        var whole = West with { End = new GridCell(8, 8) };
        var original = new FixedRegionLayout(Space, 8, 8, whole);
        var layout = new FixedRegionLayout(Space, 8, 8, West, East);
        for (int z = 0; z < 8; z++)
        for (int x = 0; x < 8; x++)
        {
            Assert.Equal(whole.Key, original.OwnerOf(new(x, z)));
            Assert.Equal(x < 4 ? West.Key : East.Key, layout.OwnerOf(new(x, z)));
        }
        Assert.Equal(West.Key, layout.OwnerOf(GridCell.FromWorld(255.99f, 64)));
        Assert.Equal(East.Key, layout.OwnerOf(GridCell.FromWorld(256, 64)));
        Assert.Null(layout.OwnerOf(new GridCell(8, 0)));
        Assert.Throws<ArgumentException>(() => new FixedRegionLayout(Space, 8, 8, West));
        Assert.Throws<ArgumentException>(() => new FixedRegionLayout(Space, 8, 8, whole, East));
        Assert.Throws<ArgumentException>(() => new FixedRegionLayout(Space, 8, 8, West, East with { Key = West.Key }));
        Assert.Throws<ArgumentException>(() => new FixedRegionLayout(Space with { Channel = 2 }, 8, 8, whole));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task SeparateMapsShareCoverageAndReplaceTheReporterBetweenSteps(int workers)
    {
        var clock = new ManualRegionTime();
        await using var runtime = new RegionRuntime(new RegionLimits { Workers = workers }, clock, automaticTimers: false);
        var areas = new FixedRegionLayout(Space, 8, 8, West, East);
        var directory = new PopulationDirectory(Space, TimeSpan.FromSeconds(15));
        var left = new RegionAssignment("west", "local", 1);
        var right = new RegionAssignment("east", "local", 1);
        Assert.True(directory.ApplyLayout(1, [left, right]));
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var key = signer.ExportSubjectPublicKeyInfo();
        var westReport = new MapPopulation(runtime, Space, left, directory, trustedKey: key, areas: areas);
        var eastReport = new MapPopulation(runtime, Space, right, directory, trustedKey: key, areas: areas);
        var westMap = new MapTestHarness();
        var eastMap = new MapTestHarness();
        var (ann, _) = await westMap.EnterAsync(1, 1, 1, "Ann", x: 100, z: 100);
        var (bob, _) = await eastMap.EnterAsync(2, 2, 2, "Bob", x: 400, z: 100);
        var (shadow, _) = await westMap.EnterAsync(2, 2, 2, "Bob", x: 110, z: 100);
        shadow.IsMain = false;
        var (loading, _) = await westMap.EnterAsync(3, 3, 3, "Loading", x: 120, z: 100);
        loading.TeleportPending = true;
        await westMap.EnterAsync(4, 4, 4, "OtherMap", mapId: 7, x: 90, z: 100);
        // Even a main session present in the wrong area cannot inflate its report.
        await westMap.EnterAsync(5, 5, 5, "Outside", x: 257, z: 100);
        using var west = new MapRegion(runtime, West.Key, westMap.Service, default, [westReport]);
        using var east = new MapRegion(runtime, East.Key, eastMap.Service, default, [eastReport]);

        async Task Advance(int seconds)
        {
            clock.Advance(TimeSpan.FromSeconds(seconds));
            runtime.Pulse();
            await Task.WhenAll(MapRegionTests.Marker(west.Loop), MapRegionTests.Marker(east.Loop));
        }

        Assert.Equal(PopulationStatus.Empty, westReport.Read().Status);
        await Advance(4);
        Assert.Equal(0, westReport.Modules.Sequence);
        await Advance(1);
        Assert.Equal(new PopulationSnapshot(PopulationStatus.Complete, 2, 2, 2, TimeSpan.Zero), westReport.Read());
        Assert.Equal(1, westReport.Modules.State!.Value.LastActivePlayers);
        Assert.Equal(1, eastReport.Modules.State!.Value.LastActivePlayers);

        byte[] image = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "FourOpen.Game.PopulationReporter.dll"));
        var signed = ModuleHostTests.Sign(image, signer);
        var changed = new TaskCompletionSource<ModuleChange>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.Equal(Admission.Accepted, west.Loop.TryPost(_ =>
        {
            changed.SetResult(westReport.Modules.Replace(signed));
            return ValueTask.CompletedTask;
        }));
        Assert.Equal(ModuleChange.Applied, await changed.Task.WaitAsync(Timeout));
        Assert.Equal((2, 1, 1, 1L), (westReport.Modules.ActiveVersion, westReport.Modules.TimerCount,
            westReport.Modules.SubscriptionCount, westReport.Modules.Sequence));
        Assert.Equal(1, eastReport.Modules.ActiveVersion);

        var move = MapTestHarness.MoveReq(0, 401, 0, 100, 90, 2, action: 3);
        Assert.Equal(Admission.Accepted, await east.SubmitAsync(BatchItem.ClientPacket(bob, move)));
        Assert.Equal(Admission.Accepted, await west.SubmitAsync(BatchItem.ClientDisconnected(ann)));
        clock.ShiftUtc(TimeSpan.FromHours(-1));
        await Advance(5);
        Assert.Equal(401f, bob.Char!.PosX);
        Assert.Equal(0, westReport.Modules.State!.Value.LastActivePlayers);
        Assert.Equal(2, westReport.Modules.Sequence);
        Assert.Equal(new PopulationSnapshot(PopulationStatus.Complete, 1, 2, 2, TimeSpan.Zero), eastReport.Read());
        eastReport.Modules.Dispose();
        await Advance(15);
        Assert.Equal(new PopulationSnapshot(PopulationStatus.Partial, 0, 1, 2, TimeSpan.Zero), westReport.Read());
        directory.MarkUnavailable();
        await Advance(5);
        Assert.Equal(PopulationStatus.Unknown, westReport.Read().Status);
        Assert.Equal(4, westReport.Modules.Sequence);
        Assert.Equal(1, west.Loop.Stats.PeakConcurrency);
        Assert.Equal(1, east.Loop.Stats.PeakConcurrency);
        Assert.Equal(westMap.Service.NowMs, eastMap.Service.NowMs);
        await runtime.StopAsync().WaitAsync(Timeout);
        westReport.Dispose();
        Assert.True(westReport.Modules.VerifyUnloads());
    }
}
