namespace TMap.Server.Map;

/// <summary>Keep the time of the observed event and its optional combat delay separately.
/// Subtract from a time in the past, never from a future anchor that may have wrapped.</summary>
internal readonly record struct RecoveryTimer(uint Start, uint Delay = 0)
{
    internal uint Anchor => unchecked(Start + Delay);

    internal bool Due(uint now, uint period) => unchecked(now - Start) >= (ulong)Delay + period;

    // Legacy callers may seed an absolute tick in the future (e.g. at 10s on a new map).
    // For timestamps near the end of the clock, the next period may span the wrap.
    internal static RecoveryTimer FromAnchor(uint tick) =>
        tick <= int.MaxValue ? new(0, tick) : new(tick);
}
