using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using FourOpen.Game.Modules;
using FourOpen.Game.Recovery;
using FourOpen.Game.Runtime;
using Xunit;

namespace FourOpen.Game.Persistence.Tests;

public sealed class RegionRecoveryTests
{
    private static Guid Id(int number) => new(number, 0, 0, new byte[8]);
    private static readonly Guid World = Id(101);
    private static readonly EntitySpace Space = new(1, 0, 7, 1, "Europe", "lab");
    private static readonly RegionKey West = new(Space, "west", 3);
    private static readonly RegionKey East = new(Space, "east", 4);
    private static readonly RegionArea Left = new(West, new(0, 0), new(2, 1));
    private static readonly RegionArea Right = new(East, new(2, 0), new(4, 1));
    private static readonly MovementStream Stream = new(World, 7, 1, Left, Right);

    private static MovementEvent Move(RegionRecovery region, int player, float x, long elapsed, int? version = null)
    {
        int next = (int)region.Sequence + 1;
        var move = region.PrepareMove(Id(next), new((uint)player), new(Id(1000 + player)), new(x, 2, 3),
            next, elapsed, DateTimeOffset.UnixEpoch.AddMilliseconds(elapsed), version);
        Assert.Equal(next - 1, region.Sequence);
        Assert.Equal(move, MovementEvent.Decode(move.Encode()));
        Assert.True(region.Apply(move));
        return move;
    }

    [Fact]
    public void CellAndAreaCrossingsAgreeAfterFullReplaySnapshotTailAndUninterruptedRun()
    {
        var live = new RegionRecovery(Stream);
        var first = Move(live, 1, 63, 500);
        var second = Move(live, 2, 193, 1_000);
        var cell = Move(live, 1, 64, 5_000);
        Assert.Equal(West, cell.Owner);
        Assert.NotEqual(first.Position.Cell, cell.Position.Cell);
        var snapshot = live.Snapshot();
        var crossing = Move(live, 1, 128, 6_000);
        var opposite = Move(live, 2, 127, 10_000);
        var fromStart = RegionRecovery.Restore(Stream, null,
            [first.Encode(), second.Encode(), cell.Encode(), crossing.Encode(), opposite.Encode()], 5);
        var fromSnapshot = RegionRecovery.Restore(Stream, snapshot, [crossing.Encode(), opposite.Encode()], 5);
        Assert.Equal(live.Snapshot(), fromStart.Snapshot());
        Assert.Equal(live.Snapshot(), fromSnapshot.Snapshot());
        Assert.Equal(East, fromSnapshot.Find(first.Character)!.Owner);
        Assert.Equal(first.Entity, fromSnapshot.Find(first.Character)!.Entity);
        Assert.Equal(West, fromSnapshot.Find(second.Character)!.Owner);
        Assert.Equal(1, fromSnapshot.ActivePlayers(West));
        Assert.Equal(1, fromSnapshot.ActivePlayers(East));
        Assert.Throws<InvalidDataException>(() => fromSnapshot.ActivePlayers(East with { Generation = 3 }));
        Assert.Equal(new PopulationCheckpoint(East, new(1, 1), 2, 15_000), fromSnapshot.Population(East));
    }

    [Fact]
    public void ReceiptSurvivesRestartAndCannotAuthorizeAnotherResultOrAnotherCharacter()
    {
        var live = new RegionRecovery(Stream);
        var first = Move(live, 1, 63, 1_000);
        var snapshot = live.Snapshot();
        var next = Move(live, 1, 120, 6_000, 2);
        var restored = RegionRecovery.Restore(Stream, snapshot, [next.Encode()], 2);
        Assert.Equal(live.Receipt(first.OperationId), restored.Receipt(first.OperationId));
        var retry = restored.PrepareMove(first.OperationId, first.Character, first.Entity, first.Position,
            first.Step, first.ElapsedMs, first.OccurredAt);
        Assert.Equal(first, retry);
        Assert.False(restored.Apply(retry));
        Assert.False(restored.Apply(next));
        Assert.Throws<InvalidDataException>(() => restored.Apply(first with { Position = new(1, 2, 3) }));
        Assert.Throws<InvalidDataException>(() => restored.Apply(first with { Character = new(2) }));
        Assert.Throws<InvalidDataException>(() => restored.Apply(first with { ElapsedMs = 501 }));
        Assert.Throws<InvalidDataException>(() => restored.PrepareMove(next.OperationId, first.Character,
            first.Entity, first.Position, 3, 7_000, first.OccurredAt));
        Assert.Equal(live.Snapshot(), restored.Snapshot());
    }

    [Fact]
    public void MissingExtraReorderedOrRepeatedRecordsNeverProduceAPartialProjection()
    {
        var live = new RegionRecovery(Stream);
        byte[] one = Move(live, 1, 63, 1_000).Encode();
        var older = live.Snapshot();
        byte[] two = Move(live, 2, 127, 2_000).Encode();
        var snapshot = live.Snapshot();
        byte[] three = Move(live, 1, 129, 5_000).Encode();
        void Reject(byte[]? image, byte[][] tail, long head) =>
            Assert.Throws<InvalidDataException>(() => RegionRecovery.Restore(Stream, image, tail, head));
        Reject(null, [one, three], 3);
        Reject(null, [two, one, three], 3);
        Reject(older, [one, two, three], 3);
        Reject(snapshot, [], 3);
        Reject(snapshot, [three], 2);
        Reject(snapshot, [], 1);
        snapshot[snapshot.Length / 2] ^= 1;
        Reject(snapshot, [three], 3);
        byte[] damaged = three.ToArray();
        damaged[^3] ^= 1;
        Reject(older, [two, damaged], 3);
        var recovered = RegionRecovery.Restore(Stream, older, [two, three], 3);
        Assert.Equal(live.Snapshot(), recovered.Snapshot());
    }

    [Fact]
    public void ScopeIsUnambiguousAndGenerationChangesCannotForkOrReopenTheStream()
    {
        static string Name(EntitySpace space) =>
            new MovementStream(World, 1, 1, new RegionArea(new(space, "a"), new(0, 0), new(4, 1))).StreamId;
        var ids = new[] { Space, Space with { Channel = 2 }, Space with { MapId = 1 },
            Space with { InstanceId = 6 }, Space with { GroupId = 9 }, Space with { World = null },
            Space with { World = "" }, Space with { Environment = null }, Space with { Environment = "" },
            Space with { Environment = "a/b", World = "c" }, Space with { Environment = "a", World = "b/c" } };
        Assert.Equal(ids.Length, ids.Select(Name).Distinct().Count());
        Assert.Equal(Stream.StreamId, Name(Space));
        Assert.Equal(Stream.StreamId, new MovementStream(World, 8, 2, Right, Left).StreamId);
        var live = new RegionRecovery(Stream);
        var move = Move(live, 1, 60, 10);
        foreach (var other in new[]
        {
            new MovementStream(Id(102), 7, 1, Left, Right),
            new MovementStream(World, 8, 1, Left, Right),
            new MovementStream(World, 7, 2, Left, Right),
            new MovementStream(World, 7, 1, Left with { Key = West with { Generation = 5 } }, Right)
        })
        {
            Assert.Throws<InvalidDataException>(() => RegionRecovery.Restore(other, live.Snapshot(), [], 1));
            Assert.Throws<InvalidDataException>(() => RegionRecovery.Restore(other, null, [move.Encode()], 1));
        }
    }

    [Fact]
    public void InvalidCoordinatesStaleInputsAndIdentityChangesFailBeforeMutation()
    {
        var live = new RegionRecovery(Stream);
        var first = Move(live, 1, 63, 5_000, 2);
        var snapshot = live.Snapshot();
        var next = live.PrepareMove(Id(2), first.Character, first.Entity, new(90, 2, 3), 2, 6_000, first.OccurredAt);
        foreach (var bad in new[]
        {
            next with { SchemaVersion = 0 }, next with { SchemaVersion = 2 }, next with { ExpectedSequence = 0 },
            next with { OperationIndex = 1 }, next with { Step = 1 }, next with { ElapsedMs = 4_999 },
            next with { ReporterVersion = 1 }, next with { ReporterVersion = 3 },
            next with { Position = new(-1, 2, 3) }, next with { Position = new(65_536, 2, 3) },
            next with { Position = new(float.NaN, 2, 3) }, next with { Position = new(1, float.PositiveInfinity, 3) },
            next with { Position = new(256, 2, 3) }, next with { Owner = East }, next with { Character = new(2) },
            next with { Entity = new(Id(1002)) }
        }) Assert.Throws<InvalidDataException>(() => live.Apply(bad));
        Assert.Equal(snapshot, live.Snapshot());
        Assert.True(live.Apply(next));
    }

    [Fact]
    public void VerifiedReporterSwapAndRestartKeepOneDeadlineWithoutReissuingAnOldSample()
    {
        using var key = ECDsa.Create();
        var pin = key.ExportSubjectPublicKeyInfo();
        var image = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "FourOpen.Game.PopulationReporter.dll"));
        var manifest = ModuleManifest.ForReporter(image).Serialize();
        byte[] Sign(byte[] data) => key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        var package = new SignedModule(manifest, Convert.ToHexString(SHA256.HashData(manifest)),
            Sign(manifest), image, Sign(image));
        var live = new RegionRecovery(Stream);
        using var host = live.Population(West).Resume(pin);
        var first = Move(live, 1, 63, 5_000);
        Assert.Equal(new PopulationCommand(1, 1), host.CloseStep(live.ElapsedMs, live.ActivePlayers(West)));
        Assert.Equal(ModuleChange.Applied, host.Replace(package));
        var swapped = Move(live, 2, 64, 6_000, host.ActiveVersion);
        Assert.Null(host.CloseStep(live.ElapsedMs, live.ActivePlayers(West)));
        var snapshot = live.Snapshot();
        var late = Move(live, 2, 129, 23_000);
        Assert.Equal(new PopulationCommand(2, 1), host.CloseStep(live.ElapsedMs, live.ActivePlayers(West)));
        var replay = RegionRecovery.Restore(Stream, null, [first.Encode(), swapped.Encode(), late.Encode()], 3);
        var recovered = RegionRecovery.Restore(Stream, snapshot, [late.Encode()], 3);
        Assert.Equal(live.Snapshot(), replay.Snapshot());
        Assert.Equal(replay.Snapshot(), recovered.Snapshot());
        var saved = recovered.Population(West);
        Assert.Equal(host.State, saved.State);
        Assert.Equal(host.Sequence, saved.Sequence);
        Assert.Equal(host.NextDueMs, saved.NextDueMs);
        Assert.Throws<InvalidDataException>(() => saved.Resume());
        using var other = ECDsa.Create();
        Assert.Throws<InvalidDataException>(() => saved.Resume(other.ExportSubjectPublicKeyInfo(), package));
        using var resumed = saved.Resume(pin, package);
        Assert.Equal((2, 1, 1), (resumed.ActiveVersion, resumed.SubscriptionCount, resumed.TimerCount));
        Assert.Null(resumed.CloseStep(24_999, 1));
        Assert.Equal(new PopulationCommand(3, 1), resumed.CloseStep(25_000, 1));
        Assert.Null(resumed.CloseStep(25_000, 1));
    }

    [Theory]
    [InlineData("module")]
    [InlineData("deadline")]
    [InlineData("skipped-sample")]
    [InlineData("double-count")]
    [InlineData("receipt")]
    [InlineData("owner")]
    [InlineData("schema")]
    public void AValidChecksumCannotMakeAnInconsistentSnapshotUsable(string fault)
    {
        var live = new RegionRecovery(Stream);
        Move(live, 1, 63, 5_000, 2);
        Move(live, 1, 62, 10_000);
        var envelope = JsonNode.Parse(live.Snapshot())!;
        var data = envelope["Data"]!;
        var west = data["Reporters"]!.AsArray().Single(r => r!["Owner"]!["Name"]!.GetValue<string>() == "west")!;
        switch (fault)
        {
            case "module": west["State"]!["Version"] = 1; break;
            case "deadline": west["NextDueMs"] = 5_000; break;
            case "skipped-sample": west["Sequence"] = 1; break;
            case "double-count": data["Reporters"]![0]!["State"]!["LastActivePlayers"] = 1; break;
            case "receipt": data["Receipts"]![0]!["Sequence"] = 42; break;
            case "owner": data["Players"]![0]!["Owner"]!["Name"] = "east"; break;
            case "schema": data["SchemaVersion"] = 0; break;
        }
        envelope["Sha256"] = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data)));
        var error = Assert.Throws<InvalidDataException>(() =>
            RegionRecovery.Restore(Stream, JsonSerializer.SerializeToUtf8Bytes(envelope), [], 2));
        Assert.DoesNotContain("checksum", error.Message);
    }
}
