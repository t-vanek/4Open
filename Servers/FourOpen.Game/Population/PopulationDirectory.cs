namespace FourOpen.Game.Population;

/// <summary>Local population projection for one map instance. Keeps one observation per
/// current assignment, including its sequence after expiry to reject late replays.</summary>
public sealed class PopulationDirectory
{
    private sealed class Entry(RegionAssignment assignment)
    {
        internal RegionAssignment Assignment { get; } = assignment;
        internal RegionPopulationSample? Last;
    }

    private readonly Lock _gate = new();
    private readonly EntitySpace _scope;
    private readonly TimeSpan _skew;
    private readonly TimeSpan _expiry;
    private Dictionary<string, Entry> _regions = new(StringComparer.Ordinal);
    private long _layout;
    private bool _available;
    private DateTimeOffset _now;

    public EntitySpace Scope => _scope;

    /// <param name="scope">The exact address shared by the directory and its reporters.</param>
    /// <param name="maxAge">Exclusive limit on the age of a report, including transit time.</param>
    /// <param name="skew">Maximum difference between the reporting and receiving clocks.</param>
    public PopulationDirectory(EntitySpace scope, TimeSpan maxAge, TimeSpan skew = default)
    {
        if (maxAge <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(maxAge));
        if (skew < TimeSpan.Zero || skew >= maxAge) throw new ArgumentOutOfRangeException(nameof(skew));
        _scope = scope;
        _skew = skew;
        _expiry = maxAge - skew;
    }

    /// <summary>Install a full, authoritative snapshot, including after a version gap.
    /// A replay of the current layout must describe exactly the same assignments.</summary>
    public bool ApplyLayout(long layout, IReadOnlyCollection<RegionAssignment> assignments)
    {
        if (layout <= 0) return false;
        var next = new Dictionary<string, Entry>(StringComparer.Ordinal);
        foreach (var assignment in assignments)
        {
            if (string.IsNullOrWhiteSpace(assignment.Region) || string.IsNullOrWhiteSpace(assignment.Owner) ||
                assignment.Generation <= 0 || !next.TryAdd(assignment.Region, new Entry(assignment)))
                return false;
        }

        lock (_gate)
        {
            if (layout < _layout || (layout == _layout && next.Count != _regions.Count)) return false;
            foreach (var (region, entry) in next)
            {
                if (_regions.TryGetValue(region, out var previous))
                {
                    if (entry.Assignment == previous.Assignment)
                    {
                        entry.Last = previous.Last;
                        continue;
                    }
                    if (entry.Assignment.Generation <= previous.Assignment.Generation) return false;
                }
                if (layout == _layout) return false;
            }

            _regions = next;
            _layout = layout;
            _available = true;
            return true;
        }
    }

    /// <summary>Only another full snapshot can restore availability.</summary>
    public void MarkUnavailable()
    {
        lock (_gate) _available = false;
    }

    /// <summary>The host supplies the authenticated owner separately from the reported claim.</summary>
    public bool TryAccept(string authenticatedOwner, RegionPopulationSample sample, DateTimeOffset now)
    {
        if (sample.Scope != _scope || sample.ActivePlayers < 0 || sample.Sequence <= 0 ||
            sample.Assignment.Region is null || authenticatedOwner != sample.Assignment.Owner)
            return false;

        lock (_gate)
        {
            Advance(now);
            if (!_available || sample.Layout != _layout ||
                !_regions.TryGetValue(sample.Assignment.Region, out var entry) ||
                sample.Assignment != entry.Assignment) return false;
            if (entry.Last is { } last &&
                (sample.Sequence <= last.Sequence || sample.ObservedAt < last.ObservedAt)) return false;

            var elapsed = _now - sample.ObservedAt;
            if (elapsed < -_skew || elapsed >= _expiry) return false;
            entry.Last = sample;
            return true;
        }
    }

    public PopulationSnapshot Read(DateTimeOffset now)
    {
        lock (_gate)
        {
            Advance(now);
            if (!_available) return new(PopulationStatus.Unknown, null, null, null, null);

            long players = 0;
            int covered = 0;
            TimeSpan oldest = TimeSpan.Zero;
            foreach (var entry in _regions.Values)
            {
                if (entry.Last is not { } last) continue;
                var elapsed = _now - last.ObservedAt;
                if (elapsed >= _expiry) continue;
                // Clock error can make a report appear younger than it is.
                var age = elapsed + _skew;
                if (age > oldest) oldest = age;
                players += last.ActivePlayers;
                covered++;
            }

            if (covered == 0) return new(PopulationStatus.Empty, null, 0, _regions.Count, null);
            var status = covered == _regions.Count ? PopulationStatus.Complete : PopulationStatus.Partial;
            return new(status, players, covered, _regions.Count, oldest);
        }
    }

    // An earlier timestamp from a concurrent caller or a wall-clock correction must not revive expired data.
    private void Advance(DateTimeOffset now)
    {
        if (now > _now) _now = now;
    }
}
