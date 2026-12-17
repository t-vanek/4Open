namespace FourOpen.Game.Runtime;

/// <summary>Half-open rectangle in cell coordinates. Edges shared by two areas belong to
/// exactly one writer. This is a fixed local layout, with no transfer or migration policy.</summary>
public readonly record struct RegionArea(RegionKey Key, GridCell Begin, GridCell End)
{
    public bool Contains(GridCell cell) =>
        cell.X >= Begin.X && cell.X < End.X && cell.Z >= Begin.Z && cell.Z < End.Z;

    internal bool Overlaps(RegionArea other) =>
        Begin.X < other.End.X && other.Begin.X < End.X && Begin.Z < other.End.Z && other.Begin.Z < End.Z;
}

public sealed class FixedRegionLayout
{
    private readonly RegionArea[] _areas;
    public EntitySpace Scope { get; }

    /// <summary>Cover [0,width) x [0,depth) once. Validate the assignment before any worker
    /// starts. The local profile has few areas, so no dense per-cell allocation is needed.</summary>
    public FixedRegionLayout(EntitySpace scope, int width, int depth, params RegionArea[] areas)
    {
        ArgumentNullException.ThrowIfNull(areas);
        if (width <= 0 || depth <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        Scope = scope;
        _areas = areas.ToArray();
        long remaining = (long)width * depth;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < _areas.Length; i++)
        {
            var a = _areas[i];
            if (a.Key.Scope != scope || a.Key.Generation <= 0 || string.IsNullOrWhiteSpace(a.Key.Name) ||
                !ids.Add(a.Key.Name) || a.Begin.X < 0 || a.Begin.Z < 0 ||
                a.End.X > width || a.End.Z > depth || a.Begin.X >= a.End.X || a.Begin.Z >= a.End.Z)
                throw new ArgumentException("Invalid area in this map instance.", nameof(areas));
            for (int j = 0; j < i; j++)
                if (a.Overlaps(_areas[j])) throw new ArgumentException("Overlapping owners.", nameof(areas));
            remaining -= (long)(a.End.X - a.Begin.X) * (a.End.Z - a.Begin.Z);
        }
        if (remaining != 0) throw new ArgumentException("Missing cell coverage.", nameof(areas));
    }

    public RegionKey? OwnerOf(GridCell cell)
    {
        foreach (var area in _areas)
            if (area.Contains(cell)) return area.Key;
        return null;
    }
}
