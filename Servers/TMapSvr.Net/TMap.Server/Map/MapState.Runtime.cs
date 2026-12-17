using FourOpen.Game.Runtime;

namespace TMap.Server.Map;

public sealed partial class MapState
{
    private RegionLoop? _region;

    // Two services can point at the same state. Never create two consumers even across hosts.
    // Rebuilding a stopped or faulted map requires a fresh state, not reuse of live objects.
    internal RegionLoop ClaimRegion(RegionRuntime runtime, RegionKey key)
    {
        lock (Owner)
        {
            if (_region != null) throw new InvalidOperationException("This map already has a region writer.");
            return _region = runtime.AddRegion(key);
        }
    }
}
