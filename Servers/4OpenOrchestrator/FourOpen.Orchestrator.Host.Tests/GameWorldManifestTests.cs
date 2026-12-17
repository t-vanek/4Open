using FourOpen.Game.Configuration;
using FourOpen.Game.Host;
using FourOpen.Game.Runtime;
using FourOpen.Orchestrator.Host.Infrastructure;
using YamlDotNet.Core;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed class GameWorldManifestTests
{
    private static readonly string Example =
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Europe.v2.example.yaml")).ReplaceLineEndings("\n");

    [Fact]
    public async Task GameHostReservesCompletionsInsideTheDeclaredMailbox()
    {
        var profile = GameHostProfile.Read(Example, "node-a");
        var limits = profile.Limits;
        Assert.Equal(2, limits.Workers);
        Assert.Equal(128, limits.MaxBatchItems);
        Assert.Equal(TimeSpan.FromMilliseconds(50), profile.TargetStep);
        Assert.Equal(128, limits.MaxCompletions);
        Assert.Equal(4096, limits.MaxItems + limits.MaxCompletions);
        Assert.Equal(262144L, limits.CompletionBytes);
        Assert.Equal(8388608L, limits.MaxBytes + limits.CompletionBytes);
        Assert.Equal(limits.MaxItems * 2, limits.HostItems);
        Assert.Equal(limits.MaxBytes * 2, limits.HostBytes);
        Assert.Throws<InvalidDataException>(() => GameHostProfile.Read(Example, "other"));

        await using var host = new RegionRuntime(limits);
        foreach (var channel in profile.Channels) host.AddRegion(new(new(channel, 0), "map"));
        Assert.Throws<InvalidOperationException>(() => host.AddRegion(new(new(3, 0), "extra")));
    }

    [Fact]
    public void NonDivisibleBudgetKeepsEveryByteAndDoesNotOverflow()
    {
        var profile = GameHostProfile.Read(Example.Replace("8388608", "4611686018427387903"), "node-b");
        var limits = profile.Limits;
        Assert.Equal(4611686018427387903L, limits.MaxBytes + limits.CompletionBytes);
        Assert.Equal(long.MaxValue - 1, limits.HostBytes + limits.CompletionBytes * 2);
    }

    [Fact]
    public void ReadsEuropeExampleWithoutChangingThePilotFormat()
    {
        var world = GameWorldManifest.Read(Example);
        Assert.Equal(("4open.io/v2", "GameWorld"), (world.ApiVersion, world.Kind));
        Assert.Equal(("europe", "lab", 0L), (world.Metadata.Name, world.Metadata.Environment, world.Metadata.BaseRevision));
        Assert.Equal(new byte[] { 1, 2 }, world.Spec.Channels);
        Assert.Equal(8388608L, world.Spec.Runtime.Mailbox.MaxBytesPerRegion);
        Assert.Equal(128, world.Spec.Runtime.Mailbox.ReservedCompletionSlots);
        Assert.Equal(0.35m, world.Spec.Simulation.Planner.MergeBelowP95Fraction);
        Assert.Equal(0.8m, world.Spec.Simulation.Planner.SplitAtP95Fraction);
        Assert.Equal(15, Assert.Single(world.Spec.Services).Settings.MaxSampleAgeSeconds);
        Assert.Equal(5, Assert.Single(world.Spec.Simulation.Modules).Settings.SampleIntervalSeconds);

        const string pilot = """
            apiVersion: 4open.io/v1
            kind: GameInstance
            metadata: {name: eu, environment: lab, baseRevision: 0}
            spec:
              packageSet: pilot
              database: {connectionRef: db}
              services:
                - {name: patch, node: alpha, type: Patch, state: Running}
            """;
        Assert.Throws<InvalidDataException>(() => GameWorldManifest.Read(pilot));
        Assert.True(Record.Exception(() => Manifest.Read(Example)) is YamlException or InvalidDataException);
        Assert.Equal("patch", Assert.Single(Manifest.Read(pilot).Spec.Services).Name);
    }

    [Theory]
    [InlineData("Observe")]
    [InlineData("Assisted")]
    [InlineData("Automatic")]
    public void AllowsOneNodeAndDifferentWellFormedReferences(string mode)
    {
        string yaml = Example.Replace("europe", "test-world").Replace("environment: lab", "environment: qa")
            .Replace("baseRevision: 0", "baseRevision: 27").Replace("runtime-lab-2", "approved-build")
            .Replace("game-database", "db-secret").Replace("[node-a, node-b, node-c]", "[local-1]")
            .Replace("minHosts: 2", "minHosts: 1").Replace("maxHosts: 3", "maxHosts: 1")
            .Replace("Assisted", mode).ReplaceLineEndings("\r\n");
        var world = GameWorldManifest.Read(yaml);
        Assert.Equal(("test-world", "qa", 27L), (world.Metadata.Name, world.Metadata.Environment, world.Metadata.BaseRevision));
        Assert.Equal("local-1", Assert.Single(world.Spec.Placement.EligibleNodes));
        Assert.Equal("db-secret", world.Spec.Database.ConnectionRef);
        Assert.Equal(mode, world.Spec.Simulation.Planner.Mode);
    }

    [Fact]
    public void RejectsUnboundedOrMultipleDocumentsAndDoesNotPrintInputOnFailure()
    {
        foreach (string yaml in new[] { "", "# empty", Example + "\n---\n" + Example, Example.PadRight(65537),
            new string('[', 13) + new string(']', 13),
            Example.Replace("game-database", "Host=localhost;Password=private-value"),
            Example.Replace("workerThreads: 2", "workerThreads: private-value") })
        {
            var error = Assert.Throws<InvalidDataException>(() => GameWorldManifest.Read(yaml));
            Assert.DoesNotContain("private-value", error.ToString());
        }
    }

    [Theory]
    [InlineData("4open.io/v2", "4open.io/v1")]
    [InlineData("kind: GameWorld", "kind: GameInstance")]
    [InlineData("name: europe", "name: &world europe")]
    [InlineData("name: europe", "name: *world")]
    [InlineData("name: europe", "name: !!str europe")]
    [InlineData("name: europe", "name: europe\n  name: east")]
    [InlineData("mode: Assisted", "mode: Assisted\n      mode: Automatic")]
    [InlineData("name: europe", "name: europa\n  <<: {environment: other}")]
    [InlineData("  environment: lab", "   environment: lab")]
    [InlineData("gameProfile:", "network: host\n  gameProfile:")]
    [InlineData("sampleIntervalSeconds: 5", "sampleIntervalSeconds: 5\n          command: execute")]
    [InlineData("baseRevision: 0", "")]
    [InlineData("baseRevision: 0", "baseRevision:")]
    [InlineData("baseRevision: 0", "baseRevision: null")]
    [InlineData("baseRevision: 0", "baseRevision: -1")]
    [InlineData("baseRevision: 0", "baseRevision: 012")]
    [InlineData("baseRevision: 0", "baseRevision: 9223372036854775808")]
    [InlineData("name: europe", "name: ../world")]
    [InlineData("environment: lab", "environment: Lab")]
    [InlineData("runtime-lab-2", "image:latest")]
    [InlineData("game-database", "/etc/db")]
    [InlineData("[1, 2]", "[]")]
    [InlineData("[1, 2]", "[1, 1]")]
    [InlineData("[1, 2]", "[null]")]
    [InlineData("[1, 2]", "[0x2]")]
    [InlineData("[1, 2]", "[256]")]
    [InlineData("node-b", "node-c")]
    [InlineData("node-b", "host/other")]
    [InlineData("node-b", "~")]
    [InlineData("minHosts: 2", "minHosts: 0")]
    [InlineData("minHosts: 2", "minHosts: 4")]
    [InlineData("maxHosts: 3", "maxHosts: 4")]
    [InlineData("replicas: 1", "replicas: 4")]
    [InlineData("replicas: 1", "replicas: 0")]
    [InlineData("4Open.Game.Runtime", "unknown")]
    [InlineData("workerThreads: 2", "workerThreads: [unfinished")]
    [InlineData("workerThreads: 2", "workerThreads: {")]
    [InlineData("workerThreads: 2", "workerThreads: 257")]
    [InlineData("reservedCompletionSlots: 128", "reservedCompletionSlots: 0")]
    [InlineData("reservedCompletionSlots: 128", "reservedCompletionSlots: 4096")]
    [InlineData("maxBytesPerRegion: 8388608", "maxBytesPerRegion: 128")]
    [InlineData("maxBytesPerRegion: 8388608", "maxBytesPerRegion: 9223372036854775807")]
    [InlineData("maxMessagesPerRegion: 4096", "maxMessagesPerRegion: 0")]
    [InlineData("maxMessagesPerTurn: 128", "maxMessagesPerTurn: 4097")]
    [InlineData("current-client", "another-client")]
    [InlineData("adaptive", "unsupported")]
    [InlineData("cellSize: 64", "cellSize: 32")]
    [InlineData("visibilityRadiusCells: 1", "visibilityRadiusCells: 2")]
    [InlineData("timingProfile: reference", "timingProfile: faster")]
    [InlineData("targetStepMs: 50", "targetStepMs: 0")]
    [InlineData("population-reporter", "other-module")]
    [InlineData("role: service", "role: operator")]
    [InlineData("scope: world", "scope: global")]
    [InlineData("sampleIntervalSeconds: 5", "sampleIntervalSeconds: 15")]
    [InlineData("sampleIntervalSeconds: 5", "sampleIntervalSeconds: 0")]
    [InlineData("mode: Assisted", "mode: Unknown")]
    [InlineData("consecutiveWindows: 3", "consecutiveWindows: 0")]
    [InlineData("sampleWindowSeconds: 30", "sampleWindowSeconds: 0")]
    [InlineData("0.35", "0.8")]
    [InlineData("0.35", "0.9")]
    [InlineData("0.8", "1.01")]
    [InlineData("0.8", ".nan")]
    [InlineData("cooldownSeconds: 120", "cooldownSeconds: 0")]
    [InlineData("maxConcurrentChanges: 1", "maxConcurrentChanges: 0")]
    [InlineData("boundary: region", "boundary: account")]
    [InlineData("checkpointSeconds: 10", "checkpointSeconds: 0")]
    [InlineData("onAuthorityLoss: pause", "onAuthorityLoss: continue")]
    public void RejectsInvalidChangesToTheLaboratoryExample(string original, string replacement)
    {
        Assert.Contains(original, Example);
        Assert.Throws<InvalidDataException>(() => GameWorldManifest.Read(Example.Replace(original, replacement)));
    }
}
