using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FourOpen.Communication;
using FourOpen.Communication.Tests;
using FourOpen.Orchestrator.Host.Infrastructure;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed partial class AgentTests
{
    private const string RevocationHeader = "4open-revoked-v1\n";

    private static void ReplaceRevocations(string path, string contents)
    {
        string temporary = path + ".new";
        File.WriteAllBytes(temporary, Encoding.UTF8.GetBytes(contents));
        File.Move(temporary, path, overwrite: true);
    }

    private sealed class RevocationLab : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("fleet-revoked-");
        internal readonly Dictionary<string, string> Pins = new() { ["alpha"] = new('A', 64), ["beta"] = new('B', 64) };
        internal readonly Operator Actor = new(Guid.NewGuid(), 1, Guid.NewGuid());
        internal readonly Fleet Fleet;
        internal string PathName => Path.Combine(_root.FullName, "revoked");

        internal RevocationLab(string? initial = RevocationHeader)
        {
            if (initial != null) ReplaceRevocations(PathName, initial);
            var catalog = Pilot();
            var set = catalog.Sets["pilot"];
            set["patch"] = new(Pause, "Patch", ["alpha", "beta"]);
            set["world"] = new(Pause, "World", ["alpha"]);
            set["map-one"] = new(Pause, "Map", ["beta"]);
            Fleet = new(_root.FullName, catalog, Pins, new Clock(), revokedPinsFile: PathName);
        }

        internal Inventory Open(string node)
        {
            var hello = new Handshake(2, node, "lab", "eu", Guid.NewGuid(), Guid.NewGuid());
            var session = Fleet.Open(hello, node, Pins[node]);
            return new(node, hello.Boot, session.Id, 1, hello.Journal, []);
        }

        internal Task<Work?> Report(Inventory frame, long sequence, params Reading[] samples) =>
            Fleet.Report(frame.Node, frame with { Sequence = sequence, Services = samples },
                (actor, _) => Task.FromResult(actor == Actor));

        internal Guid Apply(string yaml) => Fleet.Apply(Actor, Fleet.Plan(Actor, yaml).Hash, false);

        internal bool Online(string name) => JsonSerializer.SerializeToElement(Fleet.Status())
            .GetProperty("Nodes").EnumerateArray().Single(n => n.GetProperty("Name").GetString() == name)
            .GetProperty("Online").GetBoolean();

        internal string? Status(Guid id) =>
            JsonSerializer.SerializeToElement(Fleet.Operation(id)).GetProperty("Status").GetString();

        internal void RevokeAlpha() => ReplaceRevocations(PathName, RevocationHeader + Pins["alpha"] + "\n");

        public void Dispose()
        {
            Fleet.Dispose();
            _root.Delete(true);
        }
    }

    [Theory]
    [InlineData("approved")]
    [InlineData("open")]
    [InlineData("report")]
    [InlineData("status")]
    [InlineData("preview")]
    [InlineData("confirm")]
    public async Task FleetRevocationTakesEffectAtEachBoundaryWithoutDisconnectingOtherNodes(string firstCheck)
    {
        using var lab = new RevocationLab();
        var fleet = lab.Fleet;
        var alpha = lab.Open("alpha");
        var beta = lab.Open("beta");
        Assert.Null(await lab.Report(alpha, 1));
        Assert.Null(await lab.Report(beta, 1));
        var plan = fleet.Plan(lab.Actor, Document());
        Assert.True(lab.Online("alpha"));
        Assert.True(fleet.Approved(lab.Pins["alpha"]));
        lab.RevokeAlpha();

        // Do not call Approved first in every case. Each path must notice a change
        // even if the original TLS connection remains open and no new peer arrives.
        switch (firstCheck)
        {
            case "approved":
                Assert.False(fleet.Approved(lab.Pins["alpha"]));
                break;
            case "open":
                var hello = new Handshake(2, "alpha", "lab", "eu", Guid.NewGuid(), alpha.Journal);
                Assert.Throws<HubException>(() => fleet.Open(hello, "replacement", lab.Pins["alpha"]));
                break;
            case "report":
                await Assert.ThrowsAsync<HubException>(() => lab.Report(alpha, 2));
                break;
            case "status":
                Assert.False(lab.Online("alpha"));
                break;
            case "preview":
                Assert.Throws<InvalidDataException>(() => fleet.Plan(lab.Actor, Document()));
                break;
            case "confirm":
                Assert.Throws<InvalidDataException>(() => fleet.Apply(lab.Actor, plan.Hash, false));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(firstCheck));
        }

        Assert.False(lab.Online("alpha"));
        Assert.True(lab.Online("beta"));
        Assert.True(fleet.Approved(lab.Pins["beta"]));
        var operation = lab.Apply(Document().Replace("node: alpha", "node: beta", StringComparison.Ordinal));
        var work = Assert.IsType<Work>(await lab.Report(beta, 2));
        Assert.False(work.LookupOnly);
        Assert.Equal("beta", work.Step.Target.Node);
        fleet.Complete("beta", new(operation, work.Step.StepId, "Succeeded",
            new("patch", "container", "first", work.Step.Digest, true, true, Image: Pause)));
        Assert.Equal("Succeeded", lab.Status(operation));
    }

    [Fact]
    public async Task FleetRevocationDuringAsyncPermissionCheckPreventsDurableIssuance()
    {
        using var lab = new RevocationLab();
        var frame = lab.Open("alpha");
        Assert.Null(await lab.Report(frame, 1));
        var operation = lab.Apply(Document());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var permission = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = lab.Fleet.Report("alpha", frame with { Sequence = 2 }, (actor, automatic) =>
        {
            Assert.Equal(lab.Actor, actor);
            Assert.False(automatic);
            entered.SetResult();
            return permission.Task;
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(pending.IsCompleted);
            lab.RevokeAlpha();
        }
        finally { permission.TrySetResult(true); }

        Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("Pending", lab.Status(operation));
        Assert.False(lab.Online("alpha"));
        await Assert.ThrowsAsync<HubException>(() => lab.Report(frame, 3));
    }

    [Theory]
    [InlineData("lookup")]
    [InlineData("complete")]
    public async Task FleetRevocationCannotResolveOrAcknowledgeAnIssuedStep(string firstCheck)
    {
        using var lab = new RevocationLab();
        var frame = lab.Open("alpha");
        Assert.Null(await lab.Report(frame, 1));
        var operation = lab.Apply(Document());
        var issued = Assert.IsType<Work>(await lab.Report(frame, 2));
        Assert.False(issued.LookupOnly);
        var lookup = Assert.IsType<Work>(await lab.Report(frame, 3));
        Assert.True(lookup.LookupOnly);
        Assert.Equal(issued.Step, lookup.Step);
        var result = new StepResult(operation, issued.Step.StepId, "Succeeded",
            new("patch", "container", "first", issued.Step.Digest, true, true, Image: Pause));
        lab.RevokeAlpha();
        if (firstCheck == "complete")
            Assert.Throws<HubException>(() => lab.Fleet.Complete("alpha", result));
        else
            await Assert.ThrowsAsync<HubException>(() => lab.Report(frame, 4));
        Assert.Equal("Issued", lab.Status(operation));
    }

    [Fact]
    public async Task FleetRevocationOfWorldAlsoBlocksDependentMapOnAHealthyAgent()
    {
        using var lab = new RevocationLab();
        var alpha = lab.Open("alpha");
        var beta = lab.Open("beta");
        Assert.Null(await lab.Report(alpha, 1));
        Assert.Null(await lab.Report(beta, 1));
        var yaml = Document().Split("  services:")[0] + """
              groups:
                - id: 1
                  world: {name: world, node: alpha, serverId: 1, state: Running}
                  maps:
                    - {name: map-one, node: beta, serverId: 1, state: Running, configuration: {channels: [1, 2]}}
            """;
        var operation = lab.Apply(yaml);
        var world = Assert.IsType<Work>(await lab.Report(alpha, 2)).Step;
        Assert.Equal("world", world.Target.Name);
        var sample = new Reading("world", "world-id", "one", world.Digest, true, true, Image: Pause);
        lab.Fleet.Complete("alpha", new(operation, world.StepId, "Succeeded", sample));
        Assert.Null(await lab.Report(alpha, 3, sample));
        lab.RevokeAlpha();
        Assert.Null(await lab.Report(beta, 2));
        Assert.True(lab.Online("beta"));
        Assert.Equal("Pending", lab.Status(operation));
    }

    [Fact]
    public void FleetRevocationSurvivesRestoringAnOlderFileWithTheSameSizeAndTimestamp()
    {
        var previous = RevocationHeader + new string('C', 64) + "\n";
        using var lab = new RevocationLab(previous);
        var stamp = File.GetLastWriteTimeUtc(lab.PathName);
        Assert.True(lab.Fleet.Approved(lab.Pins["alpha"]));
        lab.RevokeAlpha();
        File.SetLastWriteTimeUtc(lab.PathName, stamp);
        Assert.False(lab.Fleet.Approved(lab.Pins["alpha"]));
        ReplaceRevocations(lab.PathName, previous);
        File.SetLastWriteTimeUtc(lab.PathName, stamp);
        Assert.False(lab.Fleet.Approved(lab.Pins["alpha"]));
        Assert.Throws<HubException>(() => lab.Open("alpha"));
        Assert.True(lab.Fleet.Approved(lab.Pins["beta"]));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("4open-revoked-v2\n")]
    [InlineData("4open-revoked-v1")]
    [InlineData("4open-revoked-v1\r\n")]
    [InlineData("\uFEFF4open-revoked-v1\n")]
    public void FleetRevocationRequiresAValidFileWhenConfiguredAtStartup(string? contents)
    {
        using var lab = new RevocationLab(contents);
        Assert.False(lab.Fleet.Approved(lab.Pins["alpha"]));
        Assert.Throws<HubException>(() => lab.Open("beta"));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("blank")]
    [InlineData("lowercase")]
    [InlineData("duplicate")]
    [InlineData("nonhex")]
    [InlineData("truncated")]
    [InlineData("missing-lf")]
    [InlineData("excess")]
    public async Task FleetRevocationFileErrorsBlockExistingSessionsAndNewConnections(string problem)
    {
        using var lab = new RevocationLab();
        var alpha = lab.Open("alpha");
        Assert.Null(await lab.Report(alpha, 1));
        var pin = new string('C', 64);
        if (problem == "missing") File.Delete(lab.PathName);
        else
        {
            var rows = problem switch
            {
                "blank" => "\n",
                "lowercase" => pin.ToLowerInvariant() + "\n",
                "duplicate" => pin + "\n" + pin + "\n",
                "nonhex" => new string('Z', 64) + "\n",
                "truncated" => pin[1..] + "\n",
                "missing-lf" => pin,
                "excess" => string.Concat(Enumerable.Range(1, 4097).Select(n => n.ToString("X64") + "\n")),
                _ => throw new ArgumentOutOfRangeException(nameof(problem))
            };
            ReplaceRevocations(lab.PathName, RevocationHeader + rows);
        }
        await Assert.ThrowsAsync<HubException>(() => lab.Report(alpha, 2));
        Assert.False(lab.Online("alpha"));
        Assert.False(lab.Fleet.Approved(lab.Pins["beta"]));
        Assert.Throws<HubException>(() => lab.Open("beta"));
    }

    [Fact]
    public void FleetRevocationAcceptsExactly4096RowsAndHonorsTheLastOne()
    {
        var first = string.Concat(Enumerable.Range(1, 4095).Select(n => n.ToString("X64") + "\n"));
        using var lab = new RevocationLab(RevocationHeader + first + new string('A', 64) + "\n");
        Assert.False(lab.Fleet.Approved(lab.Pins["alpha"]));
        Assert.True(lab.Fleet.Approved(lab.Pins["beta"]));
    }

    [Fact]
    public void FleetRevocationRejectsRelativePathsAndSymbolicLinks()
    {
        using var lab = new RevocationLab();
        Assert.Throws<InvalidDataException>(() =>
            new Fleet(Path.GetDirectoryName(lab.PathName)!, Pilot(), lab.Pins, _time, revokedPinsFile: "revoked"));
        if (OperatingSystem.IsWindows()) return;
        string other = lab.PathName + ".other";
        File.Move(lab.PathName, other);
        File.CreateSymbolicLink(lab.PathName, other);
        Assert.False(lab.Fleet.Approved(lab.Pins["beta"]));
    }

    [Fact]
    public void FleetRevocationConfigurationReachesTheFleetWithACertificateDerFingerprint()
    {
        var directory = Directory.CreateTempSubdirectory("fleet-di-");
        try
        {
            string At(string name) => Path.Combine(directory.FullName, name);
            using var ca = GamePeerCertificates.RootCertificate();
            using var certificate = GamePeerCertificates.Issue(ca, "alpha.test", false);
            var pin = Convert.ToHexString(SHA256.HashData(certificate.RawData));
            using var key = ECDsa.Create();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(Pilot());
            File.WriteAllBytes(At("catalog.json"), bytes);
            File.WriteAllText(At("publisher.pem"), key.ExportSubjectPublicKeyInfoPem());
            File.WriteAllBytes(At("catalog.sig"),
                key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
            ReplaceRevocations(At("revoked"), RevocationHeader);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Identity:RequireMfa"] = "true",
                ["Infrastructure:Directory"] = directory.FullName,
                ["Infrastructure:Catalog"] = directory.FullName,
                ["Infrastructure:Nodes:alpha"] = pin,
                ["Infrastructure:RevokedPinsFile"] = At("revoked")
            }).Build();
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(new Clock());
            Endpoints.Register(services, config);
            using var scope = services.BuildServiceProvider();
            var fleet = scope.GetRequiredService<Fleet>();
            Assert.True(fleet.Approved(pin));
            ReplaceRevocations(At("revoked"), RevocationHeader + pin + "\n");
            Assert.False(fleet.Approved(pin));
        }
        finally { directory.Delete(true); }
    }
}
