using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace FourOpen.Game.Modules;

public enum ModuleChange
{
    Applied = 1, NotRegistered, Busy, RestartRequired, InvalidSignature, DigestMismatch,
    InvalidManifest, InvalidAssembly, InvalidDependencies, IncompatibleVersion,
    PermissionDenied, IncompatibleState, ActivationFailed
}

/// <summary>
/// One reporter subscription per region. Its periodic deadline advances on closed steps,
/// so neither the original nor a replacement module owns a background thread or timer.
/// Only trusted code runs here. An assembly load context does not sandbox foreign code.
/// </summary>
public sealed class ModuleHost : IDisposable
{
    private const long PeriodMs = 5000;
    private readonly Lock _gate = new();
    private readonly byte[]? _publicKey;
    private readonly long _firstDeadline;
    private readonly List<WeakReference> _retired = [];
    private long? _nextDeadline;
    private long _sequence;
    private long _failedSamples;
    private bool _restartRequired;
    private bool _executing;
    private bool _verifying;
    private bool _disposed;
    private Subscription? _active;

    private sealed record Subscription(int Version, IPopulationReporter Reporter, ReporterContext? Context)
    {
        // Only committed snapshots are observable and transferable to another version.
        public PopulationState Snapshot { get; set; } = Reporter.Capture();
    }

    public ModuleHost(long startMs = 0, byte[]? trustedPublicKey = null, long initialSequence = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(startMs);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(startMs, long.MaxValue - PeriodMs);
        ArgumentOutOfRangeException.ThrowIfNegative(initialSequence);
        _firstDeadline = startMs + PeriodMs;
        _sequence = initialSequence;
        _publicKey = trustedPublicKey?.ToArray();
    }

    public long Sequence { get { lock (_gate) return _sequence; } }
    public long FailedSamples { get { lock (_gate) return _failedSamples; } }
    public bool RestartRequired { get { lock (_gate) return _restartRequired; } }
    public int ActiveVersion { get { lock (_gate) return _active?.Version ?? 0; } }
    public int SubscriptionCount { get { lock (_gate) return _active is null ? 0 : 1; } }
    public int TimerCount { get { lock (_gate) return _nextDeadline.HasValue ? 1 : 0; } }
    public long? NextDueMs { get { lock (_gate) return _nextDeadline; } }
    public PopulationState? State { get { lock (_gate) return _active?.Snapshot; } }

    public void RegisterStatic(IPopulationReporter reporter)
    {
        ArgumentNullException.ThrowIfNull(reporter);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_active is not null || _executing) throw new InvalidOperationException("The reporter is already registered.");
            if (reporter.GetType().Assembly.IsCollectible)
                throw new InvalidOperationException("A dynamic reporter requires a verified package.");
            _executing = true;
            try
            {
                _active = new(1, reporter, null);
                _nextDeadline = _firstDeadline;
            }
            finally { _executing = false; }
        }
    }

    /// <summary>
    /// Call after committing the step, using the region's monotonic clock. Missed intervals
    /// coalesce into one current count. Issuing a command does not acknowledge delivery.
    /// </summary>
    public PopulationCommand? CloseStep(long nowMs, int activeMainPlayers)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(activeMainPlayers);
        lock (_gate)
        {
            if (_executing || _active is null || _nextDeadline is not { } due || nowMs < due) return null;
            long untilNext = PeriodMs - (nowMs - due) % PeriodMs;
            _nextDeadline = nowMs <= long.MaxValue - untilNext ? nowMs + untilNext : null;
            _executing = true;
            try
            {
                var request = _active.Reporter.OnClosedStep(new ClosedPopulationStep(activeMainPlayers));
                var snapshot = _active.Reporter.Capture();
                if (request.ActivePlayers == activeMainPlayers && snapshot.LastActivePlayers == activeMainPlayers &&
                    snapshot.Version == _active.Snapshot.Version)
                {
                    _sequence = checked(_sequence + 1);
                    _active.Snapshot = snapshot;
                    return new PopulationCommand(_sequence, request.ActivePlayers);
                }
            }
            catch (Exception)
            {
                // A faulty telemetry module cannot roll back an already committed game step.
            }
            finally { _executing = false; }
            _failedSamples++;
            return null;
        }
    }

    public ModuleChange Replace(SignedModule package)
    {
        ArgumentNullException.ThrowIfNull(package);
        // Never hold the simulation boundary during signature verification or PE inspection.
        var result = package.Verify(_publicKey, out byte[] image, out var manifest);
        if (result != ModuleChange.Applied) return result;
        // A caller racing a callback retries at the next boundary instead of waiting on the module.
        if (!_gate.TryEnter()) return ModuleChange.Busy;
        try
        {
            if (_executing || _verifying) return ModuleChange.Busy;
            if (_restartRequired) return ModuleChange.RestartRequired;
            if (_active is null) return ModuleChange.NotRegistered;
            _executing = true;
            try { return Swap(_active, image, manifest!); }
            finally { _executing = false; }
        }
        finally { _gate.Exit(); }
    }

    // Keep references to the retired module and collectible assembly off the caller's stack.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private ModuleChange Swap(Subscription active, byte[] image, ModuleManifest manifest)
    {
        var context = new ReporterContext();
        IPopulationReporter? candidate = null;
        bool switched = false;
        try
        {
            var snapshot = active.Snapshot;
            using var stream = new MemoryStream(image, writable: false);
            var type = context.LoadFromStream(stream).GetType(manifest.EntryPoint, throwOnError: true)!;
            if (!typeof(IPopulationReporter).IsAssignableFrom(type)) return ModuleChange.InvalidAssembly;
            candidate = (IPopulationReporter)Activator.CreateInstance(type)!;
            candidate.Restore(snapshot);
            var replacement = new Subscription(manifest.Version, candidate, context);
            if (replacement.Snapshot != (snapshot with { Version = manifest.StateVersion }))
                return ModuleChange.IncompatibleState;

            // Commit a single reference. Clock and sequence belong to this region and stay put.
            _active = replacement;
            switched = true;
            Retire(active.Reporter, active.Context);
            return ModuleChange.Applied;
        }
        catch (Exception)
        {
            return candidate is null ? ModuleChange.ActivationFailed : ModuleChange.IncompatibleState;
        }
        finally
        {
            if (!switched) Retire(candidate, context);
        }
    }

    private void Retire(IPopulationReporter? reporter, ReporterContext? context)
    {
        try { (reporter as IDisposable)?.Dispose(); }
        catch (Exception) { _restartRequired = true; }
        if (context is null) return;
        _retired.RemoveAll(static reference => !reference.IsAlive);
        _retired.Add(new WeakReference(context, trackResurrection: true));
        try { context.Unload(); }
        catch (Exception) { _restartRequired = true; }
    }

    /// <summary>Maintenance only, off the simulation path. A surviving context requires a controlled restart.</summary>
    public bool VerifyUnloads() => VerifyUnloads(static () =>
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
    });

    internal bool VerifyUnloads(Action requestCollection)
    {
        WeakReference[] pending;
        lock (_gate)
        {
            if (_executing || _verifying) return false;
            pending = _retired.ToArray();
            _verifying = true;
        }
        bool completed = false;
        bool verified;
        try
        {
            // The simulation can continue while maintenance asks the GC to release old contexts.
            for (int attempt = 0; attempt < 5 && pending.Any(r => r.IsAlive); attempt++)
                requestCollection();
            completed = true;
        }
        finally
        {
            lock (_gate)
            {
                _verifying = false;
                if (completed && pending.Any(r => r.IsAlive)) _restartRequired = true;
                // Dispose can have retired another context during collection. Leave it for the next check.
                _retired.RemoveAll(static r => !r.IsAlive);
                verified = !_restartRequired && _retired.Count == 0;
            }
        }
        return verified;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_executing) throw new InvalidOperationException("Cannot stop in a module callback.");
            _disposed = true;
            var previous = _active;
            _active = null;
            _nextDeadline = null;
            if (previous is null) return;
            _executing = true;
            try { Retire(previous.Reporter, previous.Context); }
            finally { _executing = false; }
        }
    }

    private sealed class ReporterContext() : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly Load(AssemblyName name) => name.Name switch
        {
            "FourOpen.Game" => typeof(IPopulationReporter).Assembly,
            "System.Runtime" => Default.LoadFromAssemblyName(name),
            _ => throw new FileLoadException("Dependency outside the reporter policy.")
        };

        protected override nint LoadUnmanagedDll(string name) =>
            throw new DllNotFoundException("Reporter native dependencies are not permitted.");
    }
}
