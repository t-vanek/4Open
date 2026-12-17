using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using FourOpen.Game.Modules;
using FourOpen.Game.Recovery;
using FourOpen.Game.Runtime;
using Xunit;

namespace FourOpen.Game.Persistence.Tests;

public sealed class PopulationTimelineTests
{
    private static readonly Guid World = Guid.NewGuid();
    private static readonly RegionKey Owner = new(new(1, 0, 7, 1, "Europe", "lab"), "west", 3);

    private static (byte[] Pin, SignedModule Package) SignedReporter()
    {
        using var key = ECDsa.Create();
        var image = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "FourOpen.Game.PopulationReporter.dll"));
        var manifest = ModuleManifest.ForReporter(image).Serialize();
        byte[] Sign(byte[] data) => key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return (key.ExportSubjectPublicKeyInfo(), new(manifest, Convert.ToHexString(SHA256.HashData(manifest)),
            Sign(manifest), image, Sign(image)));
    }

    [Fact]
    public void EmptyRegionReportsEveryFiveSecondsAndRestoresWithoutReissuingPastCommands()
    {
        var movement = new RegionRecovery(new MovementStream(World, 7, 1, new RegionArea(Owner, new(0, 0), new(1, 1))));
        var originalMovement = movement.Snapshot();
        var (pin, package) = SignedReporter();
        using var live = new PopulationTimeline(World, 7, Owner, pin);
        List<byte[]> history = [];
        for (int second = 1; second <= 20; second++)
        {
            if (second == 7) Assert.Equal(ModuleChange.Applied, live.Replace(package));
            var sample = live.CloseStep(second, 1000L * second, movement.ActivePlayers(Owner));
            if (second % 5 == 0) Assert.Equal(new PopulationCommand(second / 5, 0), sample);
            else Assert.Null(sample);
            history.Add(live.Snapshot());
        }
        Assert.Equal(originalMovement, movement.Snapshot());
        Assert.Equal(new PopulationCheckpoint(Owner, new(2, 0), 4, 25_000), live.Checkpoint);
        using var replay = PopulationTimeline.Restore(World, 7, Owner, null, history, 20, pin, package);
        using var tail = PopulationTimeline.Restore(World, 7, Owner, history[12], history.Skip(13), 20, pin, package);
        foreach (var restored in new[] { replay, tail })
        {
            Assert.Equal(live.Snapshot(), restored.Snapshot());
            Assert.Equal((1, 1), (restored.SubscriptionCount, restored.TimerCount));
            Assert.Null(restored.CloseStep(5, 5_000, 0));
            Assert.Null(restored.CloseStep(20, 20_000, 0));
            Assert.Equal(live.Snapshot(), restored.Snapshot());
            Assert.Null(restored.CloseStep(21, 24_999, 0));
            Assert.Equal(new PopulationCommand(5, 0), restored.CloseStep(22, 25_000, 0));
        }

        using var resumed = PopulationTimeline.RestoreSnapshot(World, 7, Owner, history[12], pin, package);
        Assert.Equal((13L, 13_000L), (resumed.Step, resumed.ElapsedMs));
        Assert.Equal(new PopulationCheckpoint(Owner, new(2, 0), 2, 15_000), resumed.Checkpoint);
        Assert.Null(resumed.CloseStep(14, 14_999, 0));
        Assert.Equal(new PopulationCommand(3, 0), resumed.CloseStep(15, 15_000, 0));
    }

    [Fact]
    public void DeparturesBetweenSamplesAndMissedPeriodsPreserveTheLastPublishedValueAndDeadline()
    {
        using var live = new PopulationTimeline(World, 7, Owner);
        Assert.Equal(new PopulationCommand(1, 8), live.CloseStep(1, 5_000, 8));
        Assert.Null(live.CloseStep(2, 5_001, 0));
        using var restored = PopulationTimeline.RestoreSnapshot(World, 7, Owner, live.Snapshot());
        Assert.Equal(8, restored.Checkpoint.State.LastActivePlayers);
        Assert.Equal(new PopulationCommand(2, 0), restored.CloseStep(3, 23_000, 0));
        Assert.Equal(25_000, restored.Checkpoint.NextDueMs);
        var snapshot = restored.Snapshot();
        Assert.Throws<InvalidDataException>(() => restored.CloseStep(3, 23_000, 7));
        Assert.Throws<InvalidDataException>(() => restored.CloseStep(4, 22_999, 0));
        Assert.Throws<InvalidDataException>(() => restored.CloseStep(5, 25_000, 0));
        Assert.Throws<InvalidDataException>(() => restored.CloseStep(4, long.MaxValue, 0));
        Assert.Throws<InvalidDataException>(() => restored.CloseStep(4, 25_000, -1));
        Assert.Equal(snapshot, restored.Snapshot());
        Assert.Equal(new PopulationCommand(3, 1), restored.CloseStep(4, 25_000, 1));
    }

    [Fact]
    public void RestoreRequiresExactIdentityContinuousStepsAndTheTrustedReplacement()
    {
        var (pin, module) = SignedReporter();
        using var live = new PopulationTimeline(World, 7, Owner, pin);
        live.CloseStep(1, 5_000, 1);
        var original = live.Snapshot();
        Assert.Equal(ModuleChange.Applied, live.Replace(module));
        var replaced = live.Snapshot();
        Assert.Throws<InvalidDataException>(() => PopulationTimeline.RestoreSnapshot(World, 7, Owner, replaced));
        Assert.Throws<InvalidDataException>(() => PopulationTimeline.RestoreSnapshot(World, 7, Owner, replaced, pin,
            module with { AssemblySignature = [1] }));
        using var verified = PopulationTimeline.RestoreSnapshot(World, 7, Owner, replaced, pin, module);
        Assert.Equal(live.Checkpoint, verified.Checkpoint);
        using var old = PopulationTimeline.RestoreSnapshot(World, 7, Owner, original);
        old.CloseStep(2, 6_000, 1);
        var downgrade = old.Snapshot();
        Assert.Throws<InvalidDataException>(() => PopulationTimeline.Restore(World, 7, Owner, replaced, [downgrade], 2));
        Assert.Throws<InvalidDataException>(() => PopulationTimeline.Restore(World, 7, Owner, original, [], 2));
        Assert.Throws<InvalidDataException>(() => PopulationTimeline.Restore(World, 7, Owner, null, [downgrade], 2));
        Assert.Throws<InvalidDataException>(() => PopulationTimeline.Restore(World, 7, Owner, original, [original], 1));
        Assert.Throws<InvalidDataException>(() => PopulationTimeline.RestoreSnapshot(Guid.NewGuid(), 7, Owner, original));
        Assert.Throws<InvalidDataException>(() => PopulationTimeline.RestoreSnapshot(World, 8, Owner, original));
        foreach (var other in new[] { Owner with { Generation = 4 }, Owner with { Name = "east" },
                     Owner with { Scope = Owner.Scope with { InstanceId = 8 } } })
            Assert.Throws<InvalidDataException>(() => PopulationTimeline.RestoreSnapshot(World, 7, other, original));
        original[^3] ^= 1;
        Assert.Throws<InvalidDataException>(() => PopulationTimeline.RestoreSnapshot(World, 7, Owner, original));
    }

    [Fact]
    public void IdentityMustRoundTripWithoutCollapsingInvalidUnicodeIntoAReplacementCharacter()
    {
        Assert.Throws<InvalidDataException>(() => new PopulationTimeline(Guid.Empty, 7, Owner));
        Assert.Throws<InvalidDataException>(() => new PopulationTimeline(World, 0, Owner));
        Assert.Throws<InvalidDataException>(() => new PopulationTimeline(World, 7, Owner with { Generation = 0 }));
        foreach (var owner in new[] { Owner with { Name = "\ud800" },
                     Owner with { Scope = Owner.Scope with { World = "Eu\udc00" } },
                     Owner with { Scope = Owner.Scope with { Environment = "\ud800lab" } } })
            Assert.Throws<InvalidDataException>(() => new PopulationTimeline(World, 7, owner));
    }

    [Fact]
    public void RecomputedChecksumsCannotHideAChangedDeadlineOrAConflictingSample()
    {
        using var live = new PopulationTimeline(World, 7, Owner);
        live.CloseStep(1, 4_000, 1);
        var first = live.Snapshot();
        live.CloseStep(2, 5_000, 1);
        var envelope = JsonNode.Parse(live.Snapshot())!;
        var data = envelope["Data"]!;
        byte[] Encode()
        {
            envelope["Sha256"] = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data)));
            return JsonSerializer.SerializeToUtf8Bytes(envelope);
        }
        data["ActiveMainPlayers"] = 2;
        Assert.Throws<InvalidDataException>(() => PopulationTimeline.Restore(World, 7, Owner, first, [Encode()], 2));
        data["ActiveMainPlayers"] = 1;
        data["Reporter"]!["NextDueMs"] = 15_000;
        Assert.Throws<InvalidDataException>(() => PopulationTimeline.RestoreSnapshot(World, 7, Owner, Encode()));
    }
}
