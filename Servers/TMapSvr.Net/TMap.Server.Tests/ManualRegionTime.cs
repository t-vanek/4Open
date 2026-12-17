namespace TMap.Server.Tests;

/// <summary>Advance changes the clock only. The test chooses when to call RegionRuntime.Pulse.</summary>
internal sealed class ManualRegionTime : TimeProvider
{
    private long _elapsedTicks;
    private long _utcOffsetTicks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Volatile.Read(ref _elapsedTicks);
    public override DateTimeOffset GetUtcNow() =>
        DateTimeOffset.UnixEpoch.AddTicks(GetTimestamp() + Volatile.Read(ref _utcOffsetTicks));

    public void Advance(TimeSpan by)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(by, TimeSpan.Zero);
        Interlocked.Add(ref _elapsedTicks, by.Ticks);
    }

    public void ShiftUtc(TimeSpan delta) => Interlocked.Add(ref _utcOffsetTicks, delta.Ticks);
}
