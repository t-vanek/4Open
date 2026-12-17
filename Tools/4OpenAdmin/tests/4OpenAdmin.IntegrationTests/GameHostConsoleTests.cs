using System.Net;
using System.Text;
using FourOpen.Admin.Client;
using FourOpen.Game.Configuration;

namespace FourOpen.Admin.IntegrationTests;

public sealed class GameHostConsoleTests
{
    private static readonly string Example =
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Europe.v2.example.yaml"));
    private static GameHostPlan Preview() => new(Guid.NewGuid(), Guid.NewGuid(), "lab", "europe", 0,
        DateTimeOffset.UtcNow.AddSeconds(30), new('F', 64), "Preview",
        [new("node-a", "host-a", 1, new('a', 64), Guid.NewGuid(), Guid.NewGuid(), null),
         new("node-b", "host-b", 2, new('b', 64), Guid.NewGuid(), Guid.NewGuid(), null)]);

    [Fact]
    public void PopulationAcceptsOnlyChannelsInTheSupportedRange()
    {
        Assert.Equal(0, GameWorldConsole.PopulationChannel("0"));
        Assert.Equal(1, GameWorldConsole.PopulationChannel("1"));
        Assert.Equal(255, GameWorldConsole.PopulationChannel("255"));
        foreach (var value in new[] { "", "256", "-1", "+1", "1.5", "1 2", "1\0", "１", "../1", "1\n" })
            Assert.Throws<InvalidDataException>(() => GameWorldConsole.PopulationChannel(value));
    }

    [Fact]
    public void PopulationDisplaysKnownZeroAndMissingValuesOnOneLine()
    {
        var full = new GameHostPopulation("lab", "europe", 1, "Complete", 0, 1, 1, 350);
        Assert.Equal("lab/europe channel 1: Complete, players 0, regions 1/1, oldest 350 ms",
            GameWorldConsole.Describe(full));
        Assert.Equal("lab/europe channel 255: Partial, players 4000000000, regions 1/2, oldest 0 ms",
            GameWorldConsole.Describe(new GameHostPopulation("lab", "europe", 255, "Partial", 4_000_000_000L, 1, 2, 0)));
        Assert.Equal("lab/europe channel 1: Empty, players ?, regions 0/2, oldest ? ms",
            GameWorldConsole.Describe(new GameHostPopulation("lab", "europe", 1, "Empty", null, 0, 2, null)));
        Assert.Equal("lab/europe channel 1: Unknown, players ?, regions ?/?, oldest ? ms",
            GameWorldConsole.Describe(new GameHostPopulation("lab", "europe", 1, "Unknown", null, null, null, null)));
    }

    [Fact]
    public void InteractiveRestartSplitsTheOptionalServiceAndPreservesQuotedPaths()
    {
        Assert.Equal(["world-restart", "world.yaml"], InfrastructureConsole.ParseCommand("world-restart world.yaml"));
        Assert.Equal(["world-restart", "world.yaml", "host-a"],
            InfrastructureConsole.ParseCommand("world-restart  world.yaml  host-a"));
        Assert.Equal(["world-restart", "my world.yaml"],
            InfrastructureConsole.ParseCommand("world-restart \"my world.yaml\""));
        Assert.Equal(["world-restart", @"C:\my world.yaml", "host-b"],
            InfrastructureConsole.ParseCommand("world-restart \"C:\\my world.yaml\"   host-b"));
        Assert.Equal(["world-edit", "my world.yaml"], InfrastructureConsole.ParseCommand("world-edit my world.yaml"));
        Assert.Equal(["apply", "my file.yaml"], InfrastructureConsole.ParseCommand("apply \"my file.yaml\""));
        foreach (var value in new[] { "\"bad path", "\"file.yaml\"host", "\"\" host", "file.yaml\"" })
            Assert.Throws<InvalidDataException>(() => InfrastructureConsole.ParseCommand("world-restart " + value));
    }

    [Fact]
    public void SingleRestartChecksTheExactTargetAndWorldWithoutEnforcingGroupSizeOnOneTarget()
    {
        var group = Preview();
        var single = group with { Targets = [group.Targets[1]] };
        var world = GameWorldManifest.Read(Example);
        Assert.Equal(2, world.Spec.Placement.MinHosts);
        GameWorldConsole.CheckScope(world, single, "host-b");
        Assert.Throws<InvalidDataException>(() => GameWorldConsole.CheckScope(world, single));
        var text = GameWorldConsole.Describe(single, singleHost: true);
        Assert.Contains("Restart only Game Host host-b on node-b. No YAML changes will be deployed.", text);
        Assert.Contains("Players may disconnect", text);
        Assert.Contains("cannot be rolled back", text);
        Assert.DoesNotContain("host-a", text);
        Assert.DoesNotContain("group", text);
        Assert.DoesNotContain(single.Approval!, text);
        foreach (var invalid in new[]
        {
            group, single with { Environment = "other" }, single with { World = "asia" }, single with { Revision = 42 },
            single with { Targets = [] }, single with { Targets = [group.Targets[0]] },
            single with { Targets = [single.Targets[0] with { Node = "outside" }] }
        })
            Assert.Throws<InvalidDataException>(() => GameWorldConsole.CheckScope(world, invalid, "host-b"));
    }

    [Fact]
    public void RestartPreviewDoesNotDeployYamlOrPrintTheFullApprovalHash()
    {
        var plan = Preview();
        GameWorldConsole.CheckScope(GameWorldManifest.Read(Example), plan);
        var text = GameWorldConsole.Describe(plan);
        Assert.Contains($"Plan {plan.PlanId:D}   Preview   lab/europe   revision 0", text);
        Assert.Contains($"Operator {plan.OperatorId:D}", text);
        Assert.Contains("No YAML changes", text);
        Assert.Contains("Players may disconnect", text);
        Assert.Contains("cannot be rolled back", text);
        Assert.Contains("1. host-a on node-a   generation 1", text);
        Assert.Contains("2. host-b on node-b   generation 2", text);
        Assert.All(plan.Targets, target =>
        {
            Assert.Contains(target.ContainerId, text);
            Assert.Contains(target.OperationId.ToString(), text);
            Assert.Contains(target.ProcessId.ToString(), text);
        });
        Assert.DoesNotContain(plan.Approval!, text);
        Assert.DoesNotContain("game-database", text);
    }

    [Fact]
    public void RestartPreviewMustMatchTheLocalWorldRevisionAndEligibleHosts()
    {
        var plan = Preview();
        var world = GameWorldManifest.Read(Example);
        foreach (var other in new[]
        {
            plan with { Environment = "other" }, plan with { World = "another" },
            plan with { Revision = 42 }, plan with { Targets = [plan.Targets[0]] },
            plan with { Targets = [plan.Targets[0], plan.Targets[1] with { Node = "outside" }] }
        })
            Assert.Throws<InvalidDataException>(() => GameWorldConsole.CheckScope(world, other));
    }

    [Fact]
    public void ShowsUnissuedAndUnknownSeparatelyAndPointsToVerificationWithoutRetry()
    {
        var plan = Preview();
        var partial = plan with
        {
            Approval = null, Phase = "Pending",
            Targets = [plan.Targets[0] with { Outcome = "Unknown" }, plan.Targets[1]]
        };
        var text = GameWorldConsole.Describe(partial);
        Assert.Contains("generation 1   Unknown", text);
        Assert.Contains("generation 2   Not issued", text);
        var lost = GameWorldConsole.LostResponse(plan.PlanId);
        Assert.NotEqual(0, lost.Exit);
        Assert.False(lost.ReviewAgain);
        foreach (var message in new[] { text, lost.Text })
        {
            Assert.Contains("Do not retry", message);
            Assert.Contains($"world-verify {plan.PlanId:D}", message);
        }
        var resolved = partial with
        {
            Phase = "Closed", Targets = [partial.Targets[0] with { Outcome = "Succeeded" }, partial.Targets[1]]
        };
        var closed = GameWorldConsole.Describe(resolved);
        Assert.Contains("generation 1   Succeeded", closed);
        Assert.Contains("generation 2   Not issued", closed);
        Assert.Contains("does not establish game readiness", closed);
        Assert.DoesNotContain("world-verify", closed);
    }

    [Fact]
    public void DoesNotEchoTransportErrorsOrPrivatePaths()
    {
        const string privateText = "hidden\u001b[0m";
        var conflict = GameWorldConsole.Error(new HttpRequestException(privateText, null, HttpStatusCode.Conflict));
        Assert.Contains("HTTP 409", conflict);
        Assert.Contains("inventory", conflict);
        Assert.DoesNotContain("hidden", conflict);
        Assert.DoesNotContain("hidden", GameWorldConsole.Error(new IOException(privateText)));
        Assert.DoesNotContain("hidden", GameWorldConsole.Error(new UnauthorizedAccessException(privateText)));
    }

    [Fact]
    public void EditorAndDirectRestartPreserveTheExactYamlHashAcrossWindowsLineEndings()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "42");
            string yaml = Example.ReplaceLineEndings("\r\n");
            File.WriteAllText(path, yaml, new UTF8Encoding(true, true));
            Assert.Equal(yaml, YamlDraftFile.ReadWorld(path));
            var file = new YamlDraftFile(path);
            var source = file.Read(world: true);
            var buffer = new YamlBuffer(source);
            Assert.Equal(yaml, YamlConsoleEditor.WorldText(source, buffer));
            buffer.Insert("# edits\n");
            Assert.Equal("# edits\r\n" + yaml, YamlConsoleEditor.WorldText(source, buffer));
            buffer.Undo(false);
            Assert.Equal(yaml, YamlConsoleEditor.WorldText(source, buffer));
            Assert.Equal(yaml, File.ReadAllText(path));
            File.WriteAllText(path, yaml, Encoding.Unicode);
            Assert.Throws<DecoderFallbackException>(() => file.Read(world: true));
        }
        finally { directory.Delete(true); }
    }
}
