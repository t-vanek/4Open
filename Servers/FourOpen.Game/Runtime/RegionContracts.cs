namespace FourOpen.Game.Runtime;

public readonly record struct RegionKey(EntitySpace Scope, string Name, long Generation = 1);

public enum Admission { Accepted, Full, TooLarge, Stopped, Faulted, Conflict, Stale }
/// <summary>Coordinated input (e.g. a legacy world link controlling many sessions) waits for
/// earlier writes and prevents later commands overtaking it. An addressed transfer needs
/// only its own resource to be free.</summary>
public enum RegionInput { Command, Durable, Transfer, Disconnect, Timer, Completion, Telemetry, Coordinated }

/// <summary>Ordinary input and pending network writers have explicit host budgets. Dedicated
/// lanes are bounded per region, including in-flight work, and by the host's MaxRegions.</summary>
public sealed record RegionLimits
{
    public int Workers { get; init; } = 1;
    public int MaxRegions { get; init; } = 64;
    public int MaxItems { get; init; } = 256;
    public long MaxBytes { get; init; } = 1 << 20;
    public int HostItems { get; init; } = 4096;
    public long HostBytes { get; init; } = 16 << 20;
    public int MaxWriters { get; init; } = 256;
    public long WriterBytes { get; init; } = 16 << 20;
    public int MaxCompletions { get; init; } = 32;
    public long CompletionBytes { get; init; } = 256 << 10;
    public int MaxDisconnects { get; init; } = 64;
    public int MaxTimers { get; init; } = 32;
    public int MaxBatchItems { get; init; } = 32;
    public int MaxBatchBytes { get; init; } = 128 << 10;
    public TimeSpan MaxBatchTime { get; init; } = TimeSpan.FromMilliseconds(5);

    internal void Validate()
    {
        if (Workers is < 1 or > 256 || MaxRegions <= 0 || MaxItems <= 0 || MaxBytes <= 0 ||
            HostItems <= 0 || HostBytes <= 0 || MaxWriters <= 0 || WriterBytes <= 0 ||
            MaxCompletions <= 0 || CompletionBytes <= 0 || MaxDisconnects <= 0 || MaxTimers <= 0 ||
            MaxBatchItems <= 0 || MaxBatchBytes <= 0 || MaxBatchTime <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(RegionLimits));
    }
}

public readonly record struct RegionStats(int Items, long Bytes, int Reservations, long ReservedBytes,
    int PeakConcurrency, long Rejected, long Processed, int Timers, int Disconnects,
    int PeakItems, long PeakBytes, long Batches, long Failures);

public readonly record struct HostStats(int Items, long Bytes, int WaitingWriters, long WaitingBytes,
    int Reservations, int Running, int PeakConcurrency, int Regions);

/// <summary>A submitted operation may have committed even if the caller sees an exception.
/// The callback decides how to reconcile the outcome. The runtime never retries it.</summary>
public readonly record struct IoResult<T>(T? Value, Exception? Error);

/// <summary>Sequence is admission order. Step is execution order, which can differ while a
/// resource awaits I/O. Only the current turn may start an operation.</summary>
public sealed class RegionTurn
{
    private readonly RegionLoop _loop;
    public RegionKey Region => _loop.Key;
    public long Sequence { get; }
    public long Step { get; }
    public RegionInput Kind { get; }
    public TimeSpan AcceptedAt { get; }
    public TimeSpan? Due { get; }
    public TimeSpan Now { get; }
    public DateTimeOffset UtcNow { get; }

    internal RegionTurn(RegionLoop loop, RegionWork work, long step, TimeSpan now, DateTimeOffset utc)
    {
        _loop = loop;
        Sequence = work.Sequence;
        Step = step;
        Kind = work.Kind;
        AcceptedAt = work.Accepted;
        Due = work.Due;
        Now = now;
        UtcNow = utc;
    }

    /// <summary>Reserve the conflict key and maximum size of the reply before dispatch.
    /// The optional alias allows another protocol to address the same resource by a different
    /// identity. The I/O function gets immutable request data only. Access live objects in complete.</summary>
    public Admission TryStartIo<T>(Guid resource, int bytes, Func<Task<T>> execute,
        Action<RegionTurn, IoResult<T>> complete, Guid alias = default) =>
        _loop.StartIo(this, resource, bytes, execute, complete, alias);
}

internal sealed record RegionWork(long Sequence, TimeSpan Accepted, RegionInput Kind, Guid Resource,
    int Bytes, Func<RegionTurn, ValueTask> Run, RegionTimer? Alarm = null, TimeSpan? Due = null);
