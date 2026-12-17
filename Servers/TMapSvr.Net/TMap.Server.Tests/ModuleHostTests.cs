using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using FourOpen.Game.Modules;
using Xunit;

namespace TMap.Server.Tests;

public sealed class ModuleHostTests
{
    private static byte[] ReadReporter() =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "FourOpen.Game.PopulationReporter.dll"));

    // Test signing happens outside the host. A deployed host has only the independently pinned public key.
    public static SignedModule Sign(byte[] dll, ECDsa signer) =>
        Sign(dll, signer, ModuleManifest.ForReporter(dll).Serialize());

    private static SignedModule Sign(byte[] dll, ECDsa signer, byte[] manifest)
    {
        const DSASignatureFormat der = DSASignatureFormat.Rfc3279DerSequence;
        return new(manifest, Convert.ToHexString(SHA256.HashData(manifest)),
            signer.SignData(manifest, HashAlgorithmName.SHA256, der),
            dll, signer.SignData(dll, HashAlgorithmName.SHA256, der));
    }

    [Fact]
    public void OneExplicitSubscriptionTracksClosedStepsAndSkipsMissedIntervals()
    {
        using var host = new ModuleHost(startMs: 125, initialSequence: 10);
        Assert.Null(host.CloseStep(125, 3));
        Assert.Equal(0, host.TimerCount);
        host.RegisterStatic(new PopulationReporter());
        Assert.Throws<InvalidOperationException>(() => host.RegisterStatic(new PopulationReporter()));
        Assert.Equal(1, host.ActiveVersion);
        Assert.Equal(1, host.SubscriptionCount);
        Assert.Equal(1, host.TimerCount);
        Assert.Equal(5125, host.NextDueMs);
        Assert.Null(host.CloseStep(5124, 17));
        Assert.Equal(new PopulationCommand(11, 3), host.CloseStep(5125, 3));
        Assert.Null(host.CloseStep(5125, 4));
        Assert.Equal(new PopulationCommand(12, 0), host.CloseStep(21_000, 0));
        Assert.Equal(25_125, host.NextDueMs);
        Assert.Null(host.CloseStep(20_000, 22));
        Assert.Null(host.CloseStep(25_124, 22));
        Assert.Equal(new PopulationCommand(13, 22), host.CloseStep(25_125, 22));
        host.Dispose();
        Assert.Equal(0, host.TimerCount);
        Assert.Equal(0, host.SubscriptionCount);
        Assert.Null(host.CloseStep(30_125, 1));
    }

    [Fact]
    public void SignedReplacementConvertsStateAndKeepsOneDeadlineAndSequence()
    {
        using var key = ECDsa.Create();
        var pin = key.ExportSubjectPublicKeyInfo();
        using var host = new ModuleHost(trustedPublicKey: pin);
        Array.Clear(pin);
        var package = Sign(ReadReporter(), key);
        Assert.Equal(ModuleChange.NotRegistered, host.Replace(package));
        host.RegisterStatic(new PopulationReporter());
        Assert.Equal(new PopulationCommand(1, 7), host.CloseStep(5000, 7));
        Assert.Equal(new PopulationState(1, 7), host.State);
        Assert.Null(host.CloseStep(9999, 8));

        Assert.Equal(ModuleChange.Applied, host.Replace(package));
        Assert.Equal(2, host.ActiveVersion);
        Assert.Equal(10_000, host.NextDueMs);
        Assert.Equal(new PopulationState(2, 7), host.State);
        Assert.Equal(new PopulationCommand(2, 8), host.CloseStep(10_000, 8));
        Assert.Equal(ModuleChange.Applied, host.Replace(package));
        Assert.True(host.VerifyUnloads());
        Assert.Equal(new PopulationState(2, 8), host.State);
        Assert.Equal(1, host.SubscriptionCount);
        Assert.Equal(1, host.TimerCount);
        Assert.Null(host.CloseStep(10_000, 9));
        Assert.Equal(new PopulationCommand(3, 9), host.CloseStep(15_000, 9));
        host.Dispose();
        Assert.True(host.VerifyUnloads());
        Assert.False(host.RestartRequired);
    }

    [Fact]
    public void BothSignaturesAndBothDigestsMustMatchThePinnedRelease()
    {
        using var key = ECDsa.Create();
        using var other = ECDsa.Create();
        var dll = ReadReporter();
        var package = Sign(dll, key);
        var forged = Sign(dll, other);
        using var host = new ModuleHost(trustedPublicKey: key.ExportSubjectPublicKeyInfo());
        host.RegisterStatic(new PopulationReporter());
        Assert.Equal(ModuleChange.InvalidSignature, host.Replace(package with { ManifestSignature = forged.ManifestSignature }));
        Assert.Equal(ModuleChange.InvalidSignature, host.Replace(package with { AssemblySignature = forged.AssemblySignature }));
        Assert.Equal(ModuleChange.DigestMismatch, host.Replace(package with { ManifestSha256 = new string('0', 64) }));
        byte[] changed = dll.ToArray();
        changed[^1] ^= 1;
        Assert.Equal(ModuleChange.InvalidSignature, host.Replace(package with { Assembly = changed }));
        Assert.Equal(ModuleChange.DigestMismatch, host.Replace(Sign(changed, key, package.Manifest)));
        Assert.Equal(ModuleChange.InvalidAssembly, host.Replace(Sign([1, 2, 3], key)));
        Assert.Equal(ModuleChange.InvalidAssembly,
            host.Replace(Sign(File.ReadAllBytes(typeof(ModuleHost).Assembly.Location), key)));
        Assert.Equal(ModuleChange.InvalidSignature, host.Replace(package with { AssemblySignature = [1, 2, 3] }));
        using var malformedPin = new ModuleHost(trustedPublicKey: [1, 2, 3]);
        Assert.Equal(ModuleChange.InvalidSignature, malformedPin.Replace(package));
        Assert.Equal(1, host.ActiveVersion);
        Assert.Equal(new PopulationCommand(1, 13), host.CloseStep(5000, 13));
        using var staticOnly = new ModuleHost();
        staticOnly.RegisterStatic(new PopulationReporter());
        Assert.Equal(ModuleChange.InvalidSignature, staticOnly.Replace(package));
    }

    [Fact]
    public void AValidSignatureCannotExpandTheHostPolicy()
    {
        using var key = ECDsa.Create();
        using var host = new ModuleHost(trustedPublicKey: key.ExportSubjectPublicKeyInfo());
        host.RegisterStatic(new PopulationReporter());
        var dll = ReadReporter();
        var m = ModuleManifest.ForReporter(dll);
        ModuleChange Try(ModuleManifest manifest) => host.Replace(Sign(dll, key, manifest.Serialize()));
        Assert.Equal(ModuleChange.InvalidManifest, Try(m with { Name = "other" }));
        Assert.Equal(ModuleChange.InvalidManifest, Try(m with { Phase = "before-step" }));
        Assert.Equal(ModuleChange.IncompatibleVersion, Try(m with { Version = 3 }));
        Assert.Equal(ModuleChange.IncompatibleVersion, Try(m with { ContractVersion = 2 }));
        Assert.Equal(ModuleChange.PermissionDenied, Try(m with { Permissions = [.. m.Permissions, "read.players"] }));
        Assert.Equal(ModuleChange.IncompatibleState, Try(m with { StateVersion = 3 }));
        Assert.Equal(ModuleChange.IncompatibleState, Try(m with { Split = "copy" }));
        var game = m.Dependencies[0];
        var runtime = m.Dependencies[1];
        Assert.Equal(ModuleChange.InvalidDependencies, Try(m with { Dependencies = [game] }));
        Assert.Equal(ModuleChange.InvalidDependencies, Try(m with { Dependencies = [game, game] }));
        Assert.Equal(ModuleChange.InvalidDependencies, Try(m with { Dependencies = [game, runtime with { Version = 11 }] }));
        Assert.Equal(ModuleChange.InvalidDependencies,
            Try(m with { Dependencies = [game, runtime with { Requires = [game.Name] }] })); // cycle
        Assert.Equal(ModuleChange.InvalidDependencies,
            Try(m with { Dependencies = [game with { Requires = [] }, runtime with { Requires = [game.Name] }] }));
        Assert.Equal(ModuleChange.InvalidDependencies,
            Try(m with { Dependencies = [game with { Requires = [runtime.Name, runtime.Name] }, runtime] }));
        string json = Encoding.UTF8.GetString(m.Serialize());
        foreach (var extra in new[] { "\"name\":\"alias\"", "\"unrecognized\":true" })
            Assert.Equal(ModuleChange.InvalidManifest,
                host.Replace(Sign(dll, key, Encoding.UTF8.GetBytes("{" + extra + "," + json[1..]))));
        Assert.Equal(1, host.ActiveVersion);
        Assert.Equal(1, host.TimerCount);
        Assert.Equal(1, host.SubscriptionCount);
        Assert.Equal(new PopulationCommand(1, 12), host.CloseStep(5000, 12));
    }

    private sealed class Probe : IPopulationReporter, IDisposable
    {
        public int StateVersion = 1;
        public int Adjustment;
        public int DisposeCount;
        public Action? OnCall;
        private int? _last;
        public PopulationState Capture() => new(StateVersion, _last);
        public void Restore(PopulationState state) => throw new NotSupportedException();
        public PublishPopulation OnClosedStep(ClosedPopulationStep step)
        {
            OnCall?.Invoke();
            _last = step.ActiveMainPlayers;
            return new(step.ActiveMainPlayers + Adjustment);
        }
        public void Dispose() => DisposeCount++;
    }

    [Fact]
    public void FailedConversionLeavesThePreviousSubscriptionRunningAndUnloadsTheCandidate()
    {
        using var key = ECDsa.Create();
        using var host = new ModuleHost(trustedPublicKey: key.ExportSubjectPublicKeyInfo());
        var old = new Probe { StateVersion = 99 };
        host.RegisterStatic(old);
        Assert.Equal(new PopulationCommand(1, 6), host.CloseStep(5000, 6));
        Assert.Equal(ModuleChange.IncompatibleState, host.Replace(Sign(ReadReporter(), key)));
        Assert.True(host.VerifyUnloads());
        Assert.Equal(0, old.DisposeCount);
        Assert.Equal(1, host.ActiveVersion);
        Assert.Equal(new PopulationState(99, 6), host.State);
        Assert.Equal(new PopulationCommand(2, 7), host.CloseStep(10_000, 7));
    }

    [Fact]
    public void AModuleCannotReplaceItselfDuringItsOwnCallback()
    {
        using var key = ECDsa.Create();
        using var host = new ModuleHost(trustedPublicKey: key.ExportSubjectPublicKeyInfo());
        var package = Sign(ReadReporter(), key);
        ModuleChange? attempted = null;
        var old = new Probe { OnCall = () => attempted = host.Replace(package) };
        host.RegisterStatic(old);
        Assert.Equal(new PopulationCommand(1, 4), host.CloseStep(5000, 4));
        Assert.Equal(ModuleChange.Busy, attempted);
        Assert.Equal(0, old.DisposeCount);
        Assert.Equal(ModuleChange.Applied, host.Replace(package));
        Assert.Equal(1, old.DisposeCount);
        Assert.Equal(new PopulationState(2, 4), host.State);
    }

    [Fact]
    public async Task ConcurrentSwapRetriesAfterTheClosedStepFinishes()
    {
        using var key = ECDsa.Create();
        using var host = new ModuleHost(trustedPublicKey: key.ExportSubjectPublicKeyInfo());
        var package = Sign(ReadReporter(), key);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var old = new Probe
        {
            OnCall = () =>
            {
                entered.SetResult();
                if (!resume.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            }
        };
        host.RegisterStatic(old);
        var step = Task.Run(() => host.CloseStep(5000, 7));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(ModuleChange.Busy, host.Replace(package));
            Assert.Equal(0, old.DisposeCount);
        }
        finally { resume.Set(); }
        Assert.Equal(new PopulationCommand(1, 7), await step);
        Assert.Equal(ModuleChange.Applied, host.Replace(package));
        Assert.Equal(1, old.DisposeCount);
        Assert.Equal(new PopulationState(2, 7), host.State);
        var reports = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => host.CloseStep(10_000, 8))));
        Assert.Equal(new PopulationCommand(2, 8), Assert.Single(reports, report => report.HasValue));
    }

    [Fact]
    public void BadOutputCannotAdvanceSequenceOrBlockFutureSteps()
    {
        using var key = ECDsa.Create();
        using var host = new ModuleHost(trustedPublicKey: key.ExportSubjectPublicKeyInfo());
        var old = new Probe { Adjustment = 1 };
        host.RegisterStatic(old);
        Assert.Null(host.CloseStep(5000, 1));
        Assert.Equal(new PopulationState(1, null), host.State);
        old.OnCall = () => throw new InvalidOperationException();
        Assert.Null(host.CloseStep(10_000, 2));
        Assert.Equal(2, host.FailedSamples);
        Assert.Equal(ModuleChange.Applied, host.Replace(Sign(ReadReporter(), key)));
        Assert.Equal(new PopulationState(2, null), host.State);
        Assert.Equal(new PopulationCommand(1, 3), host.CloseStep(15_000, 3));
    }

    // Simulate an external callback retaining the old context beyond the swap.
    private static void InstallAndRetain(ModuleHost host, SignedModule package, List<AssemblyLoadContext> retained)
    {
        int thread = Environment.CurrentManagedThreadId;
        void Capture(object? _, AssemblyLoadEventArgs e)
        {
            if (Environment.CurrentManagedThreadId == thread && e.LoadedAssembly.IsCollectible &&
                e.LoadedAssembly.GetName().Name == "FourOpen.Game.PopulationReporter")
                retained.Add(AssemblyLoadContext.GetLoadContext(e.LoadedAssembly)!);
        }
        AppDomain.CurrentDomain.AssemblyLoad += Capture;
        try { Assert.Equal(ModuleChange.Applied, host.Replace(package)); }
        finally { AppDomain.CurrentDomain.AssemblyLoad -= Capture; }
    }

    [Fact]
    public async Task UnloadCheckExcludesOtherChecksAndSwapsButNotClosedSteps()
    {
        using var key = ECDsa.Create();
        using var host = new ModuleHost(trustedPublicKey: key.ExportSubjectPublicKeyInfo());
        host.RegisterStatic(new PopulationReporter());
        var package = Sign(ReadReporter(), key);
        var retained = new List<AssemblyLoadContext>();
        InstallAndRetain(host, package, retained);
        Assert.Single(retained);
        Assert.Equal(ModuleChange.Applied, host.Replace(package));

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var check = Task.Run(() => host.VerifyUnloads(() =>
        {
            entered.TrySetResult();
            if (!resume.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(host.VerifyUnloads());
            Assert.Equal(ModuleChange.Busy, host.Replace(package));
            Assert.Equal(new PopulationCommand(1, 1), host.CloseStep(5000, 1));
        }
        finally { resume.Set(); }
        Assert.False(await check);
        Assert.True(host.RestartRequired);
        Assert.Equal(ModuleChange.RestartRequired, host.Replace(package));
        Assert.Equal(new PopulationCommand(2, 2), host.CloseStep(10_000, 2));
        GC.KeepAlive(retained);
    }

    [Fact]
    public void DisposalDuringCollectionRequiresAnotherCheckOfTheNewlyRetiredContext()
    {
        using var key = ECDsa.Create();
        using var host = new ModuleHost(trustedPublicKey: key.ExportSubjectPublicKeyInfo());
        host.RegisterStatic(new PopulationReporter());
        var package = Sign(ReadReporter(), key);
        var retained = new List<AssemblyLoadContext>();
        InstallAndRetain(host, package, retained);
        InstallAndRetain(host, package, retained);
        Assert.Throws<OperationCanceledException>(() => host.VerifyUnloads(() => throw new OperationCanceledException()));
        Assert.False(host.VerifyUnloads(() =>
        {
            if (retained.Count == 2)
            {
                host.Dispose();
                retained.RemoveAt(0);
            }
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }));
        Assert.False(host.RestartRequired);
        // Avoid returning the last context to the stack. Debug JIT can keep such a temporary rooted.
        retained.RemoveAt(0);
        Assert.Empty(retained);
        Assert.True(host.VerifyUnloads());
    }
}
